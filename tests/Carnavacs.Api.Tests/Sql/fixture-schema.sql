-- Minimal copy of the legacy Carnaval schema: only the tables and columns the API touches.
-- TicketekTickets is created in its 2025 shape (no UsedAt) so the migration is exercised.
CREATE TABLE Espectaculos (Id int IDENTITY PRIMARY KEY, Nombre varchar(100), Habilitado bit NOT NULL);
CREATE TABLE Eventos (Id int IDENTITY PRIMARY KEY, Fecha datetime NOT NULL, FechaFin datetime NOT NULL,
    Nombre varchar(100), Habilitado bit NOT NULL, EspectaculoFk int NOT NULL REFERENCES Espectaculos(Id),
    ShowName varchar(200) NULL, QuentroEventId varchar(50) NULL, QuentroEventKey varchar(100) NULL);
CREATE TABLE Ventas (Id int IDENTITY PRIMARY KEY, Nombre varchar(100) NULL, EventoFk int NOT NULL, EstadoVentaFk int NOT NULL DEFAULT 1);
CREATE TABLE Eventos_TipoEntradas (Id int IDENTITY PRIMARY KEY, EventoFk int NOT NULL, TipoEntradaFk int NOT NULL, Quota int NULL);
CREATE TABLE AccesosEntradasQR (Id int IDENTITY PRIMARY KEY, VentaFk int NOT NULL REFERENCES Ventas(Id),
    QRCodigo varchar(32) NOT NULL, EstadoQrFk int NOT NULL);
CREATE TABLE AccesosUbicacionesQR (Id int IDENTITY(100000,1) PRIMARY KEY, VentaFk int NOT NULL REFERENCES Ventas(Id),
    QRCodigo varchar(32) NOT NULL, EstadoQrFk int NOT NULL);
CREATE TABLE AccesosDispositivos (Id int IDENTITY PRIMARY KEY, NroSerie varchar(64) NOT NULL,
    NombreAmigable varchar(100) NULL, AccesoSectorFk int NOT NULL, PuertaIngresoId int NULL);
CREATE TABLE QREntradasLecturas (Id int IDENTITY PRIMARY KEY, QrEntradaFk int NULL, Fecha datetime NOT NULL,
    EstadoQrFk int NOT NULL, AccesoDispositivoFk int NOT NULL);
CREATE TABLE TicketekTickets (Id varchar(64) NOT NULL PRIMARY KEY, Event varchar(100) NULL, Sequence int NULL,
    Barcode bigint NOT NULL, CreatedAt datetime NULL, Dlvy_type varchar(50) NULL, Mjt int NULL,
    Price_type varchar(100) NULL, Row varchar(20) NULL, Seat int NULL, Section varchar(100) NULL,
    Showname varchar(200) NULL, Status int NOT NULL, UpdatedAt datetime NULL);
CREATE TABLE EstadosQR (Id int PRIMARY KEY, Nombre varchar(50) NOT NULL);
INSERT EstadosQR VALUES (1,'Emitido'),(2,'Habilitado'),(3,'AnulacionPendiente'),(4,'Anulado'),(5,'Ingreso'),(6,'Reintento');
CREATE TABLE PuertaIngreso (Id int IDENTITY PRIMARY KEY, SobreNombre varchar(50) NULL, Enabled bit NOT NULL DEFAULT 1);
