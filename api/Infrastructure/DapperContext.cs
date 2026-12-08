using Microsoft.Data.SqlClient;
using System.Data;

namespace Carnavacs.Api.Infrastructure
{
    public class DapperContext
    {
        private readonly string _connectionString;

        public DapperContext(string connectionString)
        {
            _connectionString = Tune(connectionString);
        }

        public string ConnectionString => _connectionString;

        public IDbConnection CreateConnection() => new SqlConnection(_connectionString);

        /// <summary>
        /// Defaults for a turnstile that waits 3 s, applied only when the connection string does not
        /// set them itself:
        /// - Connect Timeout 5 s instead of 15 s: an unreachable SQL Server must fail the request
        ///   (gate stays closed, readiness drops) instead of hanging it.
        /// - Pool Blocking Period NeverBlock: after a failure SqlClient otherwise refuses new
        ///   connections for up to a minute, so validation would stay down after SQL Server is back.
        /// </summary>
        public static string Tune(string connectionString)
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            var given = connectionString.ToLowerInvariant();
            if (!given.Contains("connect timeout") && !given.Contains("connection timeout") && !given.Contains("timeout="))
                builder.ConnectTimeout = 5;
            if (!given.Contains("poolblockingperiod") && !given.Contains("pool blocking period"))
                builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
            return builder.ConnectionString;
        }
    }
}
