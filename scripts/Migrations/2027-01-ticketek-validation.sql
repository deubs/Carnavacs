/*
  Season 2027: Ticketek tickets are validated and burned in TicketekTickets.
  Idempotent: safe to run more than once. Changes no data, only adds what is missing.

  Run on the Carnaval database (SQL Server on pc100) before deploying the 2027 API:
      sqlcmd -S <server> -d Carnaval -E -i 2027-01-ticketek-validation.sql

  Before running, check whether last season left a trigger that copies TicketekTickets into
  AccesosEntradasQR (validation looks in the legacy tables first, so such a trigger keeps
  working, but then those tickets are burned there and not here):
      SELECT name, OBJECT_NAME(parent_id) FROM sys.triggers
      WHERE parent_id IN (OBJECT_ID('TicketekTickets'), OBJECT_ID('AccesosEntradasQR'));
*/
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- 1. Synced Ticketek tickets (exists since 2025; created here only on a fresh database).
IF OBJECT_ID(N'dbo.TicketekTickets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TicketekTickets (
        Id          varchar(64)   NOT NULL CONSTRAINT PK_TicketekTickets PRIMARY KEY,
        Event       varchar(100)  NULL,
        Sequence    int           NULL,
        Barcode     bigint        NOT NULL,
        CreatedAt   datetime      NULL,
        Dlvy_type   varchar(50)   NULL,
        Mjt         int           NULL,
        Price_type  varchar(100)  NULL,
        Row         varchar(20)   NULL,
        Seat        int           NULL,
        Section     varchar(100)  NULL,
        Showname    varchar(200)  NULL,
        Status      int           NOT NULL,
        UpdatedAt   datetime      NULL
    );
END;

-- 2. Burn columns: set once by the conditional UPDATE in TicketRepository; the sync never touches them.
IF COL_LENGTH('dbo.TicketekTickets', 'UsedAt') IS NULL
    ALTER TABLE dbo.TicketekTickets ADD UsedAt datetime NULL;
IF COL_LENGTH('dbo.TicketekTickets', 'UsedDevice') IS NULL
    ALTER TABLE dbo.TicketekTickets ADD UsedDevice varchar(64) NULL;
-- X-Request-Id of the scan that burned it: a retry of that scan (any API replica) is granted again.
IF COL_LENGTH('dbo.TicketekTickets', 'UsedRequestId') IS NULL
    ALTER TABLE dbo.TicketekTickets ADD UsedRequestId varchar(64) NULL;

-- 3. Lookup by barcode is on the turnstile's critical path.
-- Deferred via EXEC so SQL Server 2012 compiles after ALTER TABLE adds UsedAt/UsedDevice/UsedRequestId.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TicketekTickets_Barcode' AND object_id = OBJECT_ID('dbo.TicketekTickets'))
    EXEC(N'CREATE INDEX IX_TicketekTickets_Barcode ON dbo.TicketekTickets (Barcode, Showname)
           INCLUDE (Status, Section, UsedAt, UsedDevice, UsedRequestId);');

-- 4. Last-sync query (MAX(UpdatedAt) per show) and stats/sector aggregation per show.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TicketekTickets_Showname_UpdatedAt' AND object_id = OBJECT_ID('dbo.TicketekTickets'))
    CREATE INDEX IX_TicketekTickets_Showname_UpdatedAt ON dbo.TicketekTickets (Showname, UpdatedAt);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TicketekTickets_Showname_Status' AND object_id = OBJECT_ID('dbo.TicketekTickets'))
    EXEC(N'CREATE INDEX IX_TicketekTickets_Showname_Status ON dbo.TicketekTickets (Showname, Status)
           INCLUDE (Section, UsedAt);');

-- 4b. Persistent Ticketek sync watermark & cluster-wide sync status (updated only when a full round finishes).
IF OBJECT_ID(N'dbo.TicketekSyncWatermarks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TicketekSyncWatermarks (
        Showname        varchar(200) NOT NULL CONSTRAINT PK_TicketekSyncWatermarks PRIMARY KEY,
        LastCompletedAt datetime     NULL,
        LastSuccessUtc  datetime     NULL,
        LastAttemptUtc  datetime     NULL,
        LastTicketCount int          NOT NULL CONSTRAINT DF_TicketekSyncWatermarks_Count DEFAULT (0),
        LastError       varchar(200) NULL
    );
END;

-- 5. Reads of external tickets are logged by code (column name kept from the Quentro season).
IF COL_LENGTH('dbo.QREntradasLecturas', 'QuentroCode') IS NULL
    ALTER TABLE dbo.QREntradasLecturas ADD QuentroCode varchar(128) NULL;
IF COL_LENGTH('dbo.QREntradasLecturas', 'TicketType') IS NULL
    ALTER TABLE dbo.QREntradasLecturas ADD TicketType varchar(100) NULL;
-- Same purpose for legacy tickets: the read that burned a ticket keeps its request id.
IF COL_LENGTH('dbo.QREntradasLecturas', 'RequestId') IS NULL
    ALTER TABLE dbo.QREntradasLecturas ADD RequestId varchar(64) NULL;

-- 6. Legacy lookup by code, also on the critical path (both QR tables).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.AccesosEntradasQR') AND name = 'IX_AccesosEntradasQR_QRCodigo')
   AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                   WHERE ic.object_id = OBJECT_ID('dbo.AccesosEntradasQR') AND ic.key_ordinal = 1 AND c.name = 'QRCodigo')
    CREATE INDEX IX_AccesosEntradasQR_QRCodigo ON dbo.AccesosEntradasQR (QRCodigo) INCLUDE (EstadoQrFk, VentaFk);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.AccesosUbicacionesQR') AND name = 'IX_AccesosUbicacionesQR_QRCodigo')
   AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                   WHERE ic.object_id = OBJECT_ID('dbo.AccesosUbicacionesQR') AND ic.key_ordinal = 1 AND c.name = 'QRCodigo')
    CREATE INDEX IX_AccesosUbicacionesQR_QRCodigo ON dbo.AccesosUbicacionesQR (QRCodigo) INCLUDE (EstadoQrFk, VentaFk);

-- 7. Reads per ticket (multi-pass quota, "used at" time) and event-window stats queries.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.QREntradasLecturas') AND name = 'IX_QREntradasLecturas_QrEntradaFk_Fecha')
    CREATE INDEX IX_QREntradasLecturas_QrEntradaFk_Fecha ON dbo.QREntradasLecturas (QrEntradaFk, Fecha);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.QREntradasLecturas') AND name = 'IX_QREntradasLecturas_Fecha')
    EXEC(N'CREATE INDEX IX_QREntradasLecturas_Fecha ON dbo.QREntradasLecturas (Fecha)
           INCLUDE (EstadoQrFk, AccesoDispositivoFk, QuentroCode, TicketType);');

COMMIT TRANSACTION;

-- Eventos.ShowName must equal the Ticketek "showname" of each night:
--     SELECT Id, Fecha, Nombre, ShowName FROM Eventos WHERE Habilitado = 1 ORDER BY Fecha;
