namespace PortwayApi.Services.Configuration;

/// <summary>
/// CORS policy wiring; never AllowAnyOrigin in production, operators configure Console:CorsOrigins
/// </summary>
public static class CorsConfigurationExtensions
{
    private const string PolicyName = "AllowConfiguredOrigins";

    /// <summary>
    /// Response headers a browser client reads for retries, caching, concurrency and lifecycle
    /// </summary>
    public static readonly string[] ExposedHeaders =
    [
        "ETag", "Location", "Retry-After", "RateLimit", "RateLimit-Policy",
        "X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset", "X-RateLimit-Resource", "X-RateLimit-Used",
        "Deprecation", "Sunset", "Link"
    ];

    public static WebApplicationBuilder AddPortwayCors(this WebApplicationBuilder builder)
    {
        var corsOrigins = builder.Configuration.GetSection("Console:CorsOrigins").Get<string[]>() ?? [];
        if (!builder.Environment.IsDevelopment())
        {
            builder.Services.AddCors(options =>
            {
                options.AddPolicy(PolicyName, policy =>
                {
                    if (corsOrigins.Length > 0)
                    {
                        policy.WithOrigins(corsOrigins)
                              .AllowAnyMethod()
                              .AllowAnyHeader()
                              .WithExposedHeaders(ExposedHeaders)
                              .AllowCredentials();
                    }
                    else
                    {
                        // No origins configured; block all cross-origin requests
                        policy.SetIsOriginAllowed(_ => false);
                    }
                });
            });
        }

        return builder;
    }

    public static WebApplication UsePortwayCors(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment())
        {
            app.UseCors(PolicyName);
        }
        else
        {
            // Development only: allow all origins for local testing convenience
            app.UseCors(corsBuilder =>
            {
                corsBuilder.AllowAnyOrigin()
                           .AllowAnyMethod()
                           .AllowAnyHeader()
                           .WithExposedHeaders(ExposedHeaders);
            });
        }

        return app;
    }
}
