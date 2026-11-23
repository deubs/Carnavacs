using Carnavacs.Api.Domain;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure.Interfaces;
using System.Security.Cryptography;
using System.Text;

namespace Carnavacs.Api.Infrastructure
{
    /// <summary>Thrown for every rejected login. The message is safe to show to the caller.</summary>
    public class LoginFailedException : Exception
    {
        public LoginFailedException() : base("Invalid credentials") { }
    }

    public class LoginManager
    {
        public const int MaxFailedAttempts = 5;
        public static readonly TimeSpan LockoutWindow = TimeSpan.FromMinutes(10);

        private readonly IConfiguration _config;
        private readonly IUnitOfWork _unitOfWork;
        private readonly TokenHandler _tokenHandler;
        private readonly ILogger<LoginManager> _logger;
        private readonly HashSet<string> _allowedRoles;

        public LoginManager(IConfiguration config, IUnitOfWork unitOfWork, TokenHandler tokenHandler, ILogger<LoginManager> logger)
        {
            _config = config;
            _unitOfWork = unitOfWork;
            _tokenHandler = tokenHandler;
            _logger = logger;
            _allowedRoles = new HashSet<string>(
                config.GetSection("Auth:AllowedRoles").Get<string[]>() ?? [],
                StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Checks username and password and returns a token. Every rejection raises
        /// <see cref="LoginFailedException"/> with the same message; the reason goes to the log.
        /// </summary>
        public async Task<LoginResponse> Login(LoginModel login)
        {
            if (string.IsNullOrWhiteSpace(login.Username) || string.IsNullOrEmpty(login.Password))
                throw new LoginFailedException();

            var user = await _unitOfWork.Users.GetByUsernameAsync(login.Username);
            if (user == null)
            {
                // Spend the same hashing work as for a real user.
                HashPassword(login.Password);
                _logger.LogWarning("Login rejected: unknown or ambiguous user {Username}", login.Username);
                throw new LoginFailedException();
            }

            var now = DateTime.Now;
            if (IsTemporarilyLocked(user, now))
            {
                _logger.LogWarning("Login rejected: user {UserId} has too many failed attempts", user.Id);
                throw new LoginFailedException();
            }

            if (!PasswordMatches(login.Password, user.Password))
            {
                await _unitOfWork.Users.RegisterFailedLoginAsync(user.Id, now, LockoutWindow);
                _unitOfWork.Commit();
                _logger.LogWarning("Login rejected: wrong password for user {UserId}", user.Id);
                throw new LoginFailedException();
            }

            await AuthorizeAsync(user);

            await _unitOfWork.Users.RegisterSuccessfulLoginAsync(user.Id, now);
            _unitOfWork.Commit();

            return new LoginResponse
            {
                Token = _tokenHandler.BuildToken(user),
                User = user
            };
        }

        /// <summary>
        /// Returns the user if the account may use the dashboard right now, without a password.
        /// Used by the dashboard to re-check an account on passkey login.
        /// </summary>
        public async Task<User?> GetAuthorizedUser(string username)
        {
            if (string.IsNullOrWhiteSpace(username))
                return null;
            var user = await _unitOfWork.Users.GetByUsernameAsync(username);
            if (user == null)
                return null;
            try
            {
                await AuthorizeAsync(user);
                return user;
            }
            catch (LoginFailedException)
            {
                return null;
            }
        }

        /// <summary>Account state and role checks shared by password and passkey logins.</summary>
        private async Task AuthorizeAsync(User user)
        {
            if (!user.IsActive)
            {
                _logger.LogWarning("Login rejected: user {UserId} is not approved, is locked out or is deleted", user.Id);
                throw new LoginFailedException();
            }

            user.Roles = (await _unitOfWork.Users.GetRolesByUserIdAsync(user.Id)).ToList();

            // Usuarios is the membership table of the whole ticketing site, so a valid password
            // is not enough: the account must hold one of the roles listed in Auth:AllowedRoles.
            // With no roles configured nobody gets in.
            if (!user.Roles.Any(_allowedRoles.Contains))
            {
                _logger.LogWarning("Login rejected: user {UserId} holds none of the roles in Auth:AllowedRoles ({Configured} configured)",
                    user.Id, _allowedRoles.Count);
                throw new LoginFailedException();
            }
        }

        private static bool IsTemporarilyLocked(User user, DateTime now) =>
            user.FailedPasswordAttemptCount >= MaxFailedAttempts
            && user.FailedPasswordAttemptWindowStart is DateTime start
            && now - start < LockoutWindow;

        private bool PasswordMatches(string password, string? storedHash)
        {
            var computed = HashPassword(password);
            if (string.IsNullOrEmpty(storedHash))
                return false;
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(computed), Encoding.UTF8.GetBytes(storedHash));
        }

        // Legacy ASP.NET Membership format: base64(HMAC-SHA1(validationKey, UTF-16LE(password))).
        private string HashPassword(string password)
        {
            var validationKey = _config["Membership:ValidationKey"]!;
            using var hmac = new HMACSHA1(Convert.FromHexString(validationKey));
            return Convert.ToBase64String(hmac.ComputeHash(Encoding.Unicode.GetBytes(password)));
        }
    }

    public class LoginResponse
    {
        public string Token { get; set; } = string.Empty;
        public User User { get; set; } = null!;
    }
}
