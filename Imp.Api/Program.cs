using Imp.Api.Data;
using Imp.Api.Errors;
using Serilog;
using Serilog.Events;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.OpenApi;
using System.Text.Json.Serialization;

Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

// Set up the error logger
builder.Host.UseSerilog((context, services, config) => config
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(context.HostingEnvironment.ContentRootPath, "logs", "imp-.log"),
        restrictedToMinimumLevel: LogEventLevel.Warning,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30
    )
);

// Add services to the container.
var connectionString = builder.Configuration.GetConnectionString("IMP")
    ?? throw new InvalidOperationException("Connection string 'IMP' was not found. Check Imp.Api/appsettings.Development.json.");
builder.Services.AddSingleton<IDbConnectionFactory>(new MySqlConnectionFactory(connectionString));
builder.Services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();

// Sign-in tokens (docs/api/auth.md). The secret comes from appsettings.Development.json on your computer,
// and from the Jwt__Secret environment variable on the live server.
var jwtSecret = builder.Configuration["Jwt:Secret"]
    ?? throw new InvalidOperationException("Jwt:Secret was not found. Check Imp.Api/appsettings.Development.json, or set Jwt__Secret on the server.");
var tokenService = new TokenService(jwtSecret);
builder.Services.AddSingleton(tokenService);
builder.Services.AddSingleton<TokenEvents>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => {
        // Keep the claim names as they are in the token (sub, kind, deviceId) instead of long .NET names.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = tokenService.ValidationParameters;
        // TokenEvents does the database checks (TokenValidated) and writes the 401 reply (Challenge).
        options.EventsType = typeof(TokenEvents);
    });

// Endpoints use [Authorize(Policy = "Session")] or [Authorize(Policy = "Device")]. Each checks the token's kind.
builder.Services.AddAuthorization(AuthPolicies.AddTo);

builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options => {
        // Weird errors become a normal ApiError
        options.InvalidModelStateResponseFactory = _ =>
            throw new ApiError(StatusCodes.Status400BadRequest, "The request body is invalid.");
    }
).AddJsonOptions(options => options.JsonSerializerOptions.NumberHandling = JsonNumberHandling.Strict);
// Numbers must be sent as numbers, not strings (both copies of the JSON settings). Without Strict, the OpenAPI document
// lists number parameters (like the box id) as integer or string, which Swagger UI can't fill in.
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict);
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi(options => {
    // Adds the Authorize button to Swagger, where a device or session token can be pasted in.
    options.AddDocumentTransformer((document, context, ct) => {
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Paste a device or session token, without the word Bearer.",
        };
        document.Security = [
            new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", document)] = [] }
        ];
        return Task.CompletedTask;
    });

    // PUT body's lastUpdatedAt: Swagger would fill in now, which never matches (409). Not a date, so 400 if left in
    options.AddSchemaTransformer((schema, context, ct) => {
        var property = context.JsonPropertyInfo;
        if (property?.DeclaringType == typeof(Imp.Api.Models.SaveBoxRequest) && property.Name == "lastUpdatedAt")
            schema.Examples = [System.Text.Json.Nodes.JsonValue.Create("copy from GET /api/boxes/{id}, or null")];
        return Task.CompletedTask;
    });
});

// Which web pages may call the API from a browser (CORS). Only the app running in Chrome needs this: the Android app
// is not a web page. Development allows any page. Everywhere else, only the addresses in Cors:AllowedOrigins, which the
// live server sets as Cors__AllowedOrigins__0, Cors__AllowedOrigins__1, and so on. With none set, no web page is allowed.
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(o => {
    o.AddPolicy("Dev", p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
    // Sign-in sends its tokens in the Authorization header, not in cookies, so credentials stay off.
    o.AddPolicy("Web", p => p.WithOrigins(allowedOrigins)
        .WithHeaders("Authorization", "Content-Type")
        .WithMethods("GET", "POST", "PUT", "DELETE"));
});

var app = builder.Build();

// Error handler: must stay first so it catches errors from everything below it.
app.Use(async (context, next) => {
    try {
        await next();
    } catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) {
        // Caller disconnected, no one to give error to
    } catch (Exception ex) {
        var traceId = context.TraceIdentifier;
        var apiError = ex as ApiError;
        var status = apiError?.StatusCode ?? StatusCodes.Status500InternalServerError;

        // Log real exception with stack trace
        app.Logger.Log(
            status >= 500 ? LogLevel.Error : LogLevel.Warning, ex,
            "{Method} {Path} failed with {Status} (trace {TraceId})",
            context.Request.Method, context.Request.Path, status, traceId);

        // Too late to change the response
        if (context.Response.HasStarted) throw;

        context.Response.StatusCode = status;

        // code and details are left out entirely when there aren't any (docs/api/README.md)
        if (apiError is null) {
            await context.Response.WriteAsJsonAsync(new {
                error = "Something went wrong. Please try again later.",
                traceId
            });
        } else {
            var body = new Dictionary<string, object> { ["error"] = apiError.Message };
            if (apiError.Code != null) {
                body["code"] = apiError.Code;
            }
            if (apiError.Details != null) {
                body["details"] = apiError.Details;
            }

            await context.Response.WriteAsJsonAsync(body);
        }
    }
});

// Errors the framework sends with no body (an unknown URL, the wrong method) get the same JSON shape.
app.UseStatusCodePages(async statusContext => {
    var response = statusContext.HttpContext.Response;
    var error = response.StatusCode switch {
        StatusCodes.Status404NotFound => "This address doesn't exist on the server.",
        StatusCodes.Status405MethodNotAllowed => "This address doesn't accept this kind of request.",
        _ => "The request couldn't be completed."
    };
    await response.WriteAsJsonAsync(new { error });
});

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(o => o.SwaggerEndpoint("/openapi/v1.json", "IMP API"));
}

app.UseCors(app.Environment.IsDevelopment() ? "Dev" : "Web");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
