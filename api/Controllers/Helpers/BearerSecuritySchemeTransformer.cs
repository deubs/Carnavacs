using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Carnavacs.Api.Controllers.Helpers
{
    /// <summary>Describes the two ways to authenticate in the generated OpenAPI document (Development only).</summary>
    internal sealed class BearerSecuritySchemeTransformer : IOpenApiDocumentTransformer
    {
        public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
        {
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                ["Bearer"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    In = ParameterLocation.Header,
                    BearerFormat = "Json Web Token"
                },
                [ApiKeyDefaults.Scheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    Name = ApiKeyDefaults.HeaderName,
                    In = ParameterLocation.Header
                }
            };
            document.Info = new()
            {
                Title = "Carnavacs.API",
                Version = "v1",
                Description = "API for Carnaval del Pais"
            };
            return Task.CompletedTask;
        }
    }
}
