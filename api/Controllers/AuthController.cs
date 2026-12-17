using Carnavacs.Api.Domain;
using Carnavacs.Api.Domain.Entities;
using Carnavacs.Api.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Carnavacs.Api.Controllers
{
    [Produces("application/json")]
    [Route("[controller]")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class AuthController : BaseApiController
    {
        private readonly LoginManager _loginManager;
        private readonly ILogger<AuthController> _logger;

        public AuthController(LoginManager loginManager, ILogger<AuthController> logger)
        {
            _loginManager = loginManager;
            _logger = logger;
        }

        /// <summary>
        /// User Login. Returns JWT token and user info.
        /// </summary>
        /// <param name="login">LoginModel with username and password</param>
        [HttpPost]
        [AllowAnonymous]
        [EnableRateLimiting("login")]
        [ProducesResponseType<ApiResponse<LoginResponse>>(StatusCodes.Status200OK)]
        public async Task<IActionResult> Login([FromBody] LoginModel login)
        {
            try
            {
                var result = await _loginManager.Login(login);
                return Ok(new ApiResponse<LoginResponse> { Success = true, Result = result });
            }
            catch (LoginFailedException ex)
            {
                return BadRequest(new ApiResponse<LoginResponse> { Success = false, Message = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Login failed with an unexpected error");
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new ApiResponse<LoginResponse> { Success = false, Message = "Login failed" });
            }
        }

        /// <summary>
        /// Current state of an account, for the dashboard server to re-check a user on passkey
        /// login. Returns Success=false when the account may not log in any more.
        /// </summary>
        [HttpGet("User")]
        [Authorize(Policy = "RequireApiKey")]
        public async Task<ApiResponse<User>> GetUser(string username)
        {
            try
            {
                var user = await _loginManager.GetAuthorizedUser(username);
                return new ApiResponse<User> { Success = user != null, Result = user };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking user state");
                return new ApiResponse<User> { Success = false, Message = "Unexpected error" };
            }
        }
    }
}
