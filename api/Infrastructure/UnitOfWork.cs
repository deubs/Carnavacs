using Carnavacs.Api.Infrastructure.Interfaces;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Data.Common;

namespace Carnavacs.Api.Infrastructure
{
    public class UnitOfWork : IUnitOfWork
    {
        private IEventRepository? _eventRepository;
        private IGateRepository? _gateRepository;
        private ITicketRepository? _ticketRepository;
        private IUserRepository? _userRepository;

        private readonly DapperContext _context;
        private IDbConnection? _connection;
        private IDbTransaction? _transaction;
        private bool _disposed;
        private readonly IQuentroApiClient? _quentroApiClient;
        private readonly TicketSources _sources;

        // The connection and transaction are opened on first repository use, not when the
        // unit of work is created: requests that never touch the database (cached ticket
        // answers, rejected calls) no longer hold a pooled connection and an open transaction.
        public UnitOfWork(DapperContext context, TicketSources? sources = null, IQuentroApiClient? quentroApiClient = null)
        {
            _context = context;
            _sources = sources ?? TicketSources.Default;
            _quentroApiClient = quentroApiClient;
        }

        private IDbTransaction Transaction
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_connection == null)
                {
                    _connection = _context.CreateConnection();
                    _connection.Open();
                }
                return _transaction ??= _connection.BeginTransaction();
            }
        }

        public IEventRepository Events => _eventRepository ??= new EventRepository(Transaction);

        public IGateRepository Gates => _gateRepository ??= new GateRepository(Transaction);

        public ITicketRepository Tickets => _ticketRepository ??= new TicketRepository(Transaction, _sources, _quentroApiClient);

        public IUserRepository Users => _userRepository ??= new UserRepository(Transaction);

        public void Commit()
        {
            // Nothing was read or written: nothing to commit.
            if (_transaction == null)
                return;
            try
            {
                _transaction.Commit();
            }
            catch
            {
                try { _transaction.Rollback(); } catch { }
                throw;
            }
            finally
            {
                _transaction.Dispose();
                // The next repository access starts a new transaction on the same connection.
                _transaction = null;
                resetRepositories();
            }
        }

        private void resetRepositories()
        {
            _eventRepository = null;
            _gateRepository = null;
            _ticketRepository = null;
            _userRepository = null;
        }

        public void Dispose()
        {
            dispose(true);
            GC.SuppressFinalize(this);
        }

        private void dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    if (_transaction != null)
                    {
                        _transaction.Dispose();
                        _transaction = null;
                    }
                    if (_connection != null)
                    {
                        _connection.Dispose();
                        _connection = null;
                    }
                }
                _disposed = true;
            }
        }

        ~UnitOfWork()
        {
            dispose(false);
        }
    }
}
