using System.Text.Json.Serialization;

namespace Carnavacs.Api.Domain.Entities
{
    public class Event
    {
        public int Id { get; set; }
        public DateTime Fecha { get; set; }
        public DateTime FechaFin { get; set; }
        public string Nombre { get; set; }
        public  bool Habilitado { get; set; }

        public string ShowName { get; set; }
        public string? QuentroEventId { get; set; }
        [JsonIgnore]
        public string? QuentroEventKey { get; set; }
    }
}
