using Microsoft.AspNetCore.Mvc;

namespace Carnavacs.Api.Controllers
{
    [Route("[controller]")]
    [ApiController]
    public class BaseApiController : ControllerBase
    {
        /// <summary>
        /// Address of the caller as seen by the server. Devices are registered in
        /// AccesosDispositivos.NroSerie by this value, so it must not come from a header the
        /// caller controls. If the API is ever placed behind a reverse proxy, configure the
        /// ForwardedHeaders middleware with KnownProxies instead of reading the header here.
        /// </summary>
        protected string? getClientIP()
        {
            var address = HttpContext.Connection.RemoteIpAddress;
            if (address == null)
                return null;
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            return address.ToString();
        }
    }
}
