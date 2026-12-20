using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

internal static class SwaggerDocumentation
{
    private const string SendKeyScheme = "BeeonSendKey";

    public static void Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Beeon Push API";
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[SendKeyScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                Description = "Informe o valor de BEEON_SEND_KEY."
            };
            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            var path = context.Description.RelativePath;
            if (path == "api/v1/messages")
            {
                operation.Security =
                [
                    new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(SendKeyScheme, context.Document)] = []
                    }
                ];
                AddRequiredHeader(operation, "Idempotency-Key", "Use uma chave por mensagem e repita a mesma chave ao reenviar o mesmo conteúdo.",
                    new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = 100 });
            }
            else if (path?.StartsWith("api/", StringComparison.Ordinal) == true)
            {
                operation.Description = path == "api/session"
                    ? "Cria ou recupera a sessão e define o cookie do painel no navegador."
                    : "Requer o cookie do painel obtido em POST /api/session.";
                AddRequiredHeader(operation, "X-Beeon", "Informe panel.",
                    new OpenApiSchema { Type = JsonSchemaType.String, Default = "panel" });
            }
            return Task.CompletedTask;
        });
    }

    private static void AddRequiredHeader(OpenApiOperation operation, string name, string description, OpenApiSchema schema)
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = name,
            In = ParameterLocation.Header,
            Required = true,
            Description = description,
            Schema = schema
        });
    }
}
