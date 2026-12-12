using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.WebApi.Options;
using AdaskoTheBeAsT.FileScan.WebApi.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace AdaskoTheBeAsT.FileScan.WebApi.Extensions;

internal static class OpenApiExtensions
{
    public static OpenApiSettings AddFileScanOpenApi(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddOptions<OpenApiSettings>()
            .BindConfiguration(OpenApiSettings.SectionName)
            .ValidateOnStart();

        var settings = new OpenApiSettings();
        builder.Configuration.GetSection(OpenApiSettings.SectionName).Bind(settings);

        if (settings.Enabled)
        {
            builder.Services.AddOpenApi(options =>
            {
                options.AddDocumentTransformer((
                    document,
                    _,
                    _) =>
                {
                    AddBearerSecurityScheme(document);
                    return Task.CompletedTask;
                });
            });
        }

        return settings;
    }

    public static void MapFileScanOpenApi(
        this IEndpointRouteBuilder endpoints,
        OpenApiSettings settings,
        AuthenticationSettings authSettings)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(authSettings);

        if (!settings.Enabled)
        {
            return;
        }

        var openApiEndpoint = endpoints.MapOpenApi();
        if (settings.RequireAuthorization
            && authSettings.Enabled)
        {
            openApiEndpoint.RequireAuthorization(FileScanAuthConstants.ScanPolicy);
        }
        else
        {
            openApiEndpoint.AllowAnonymous();
        }
    }

    private static void AddBearerSecurityScheme(OpenApiDocument document)
    {
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
        document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Microsoft Entra ID JWT Bearer access token.",
        };

        document.Security ??= [];
        document.Security.Add(
            new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("Bearer", document)] = [],
            });
    }
}
