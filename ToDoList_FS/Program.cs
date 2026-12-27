using System.Threading.RateLimiting;
using MongoDB.Driver;
using System.Text;
using ToDoList_FS;
using ToDoList_FS.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllers();
builder.Services.AddSignalR();

// Add health checks
builder.Services.AddHealthChecks();

// Get MongoDB connection string from environment or fallback to hardcoded value
var mongoConnectionString = builder.Configuration["MONGO_CONNECTION_STRING"] ??
    throw new InvalidOperationException("MONGO_CONNECTION_STRING is required.");

// Remove any ssl/tlsAllowInvalidCertificates from connection string if present
mongoConnectionString = mongoConnectionString.Replace("&ssl=true", "").Replace("ssl=true", "").Replace("&tlsAllowInvalidCertificates=true", "").Replace("tlsAllowInvalidCertificates=true", "");

builder.Services.AddSingleton<IMongoClient>(s =>
{
    try
    {
        MongoClientSettings settings = MongoClientSettings.FromUrl(new MongoUrl(mongoConnectionString));
        // Always enforce TLS 1.2
        settings.SslSettings = new SslSettings 
        { 
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 
        };
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(5);
        return new MongoClient(settings);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"MongoDB connection error: {ex}");
        throw;
    }
});

builder.Services.AddScoped<MongoDBService>();

// Configure Cloudinary
builder.Services.Configure<CloudinarySettings>(
    builder.Configuration.GetSection("Cloudinary"));

builder.Services.AddScoped<ICloudinaryService, CloudinaryService>();

// Allow CORS with a more flexible policy for production
builder.Services.AddCors(options =>
{
    options.AddPolicy("CorsPolicy",
       policy => policy
           .WithOrigins(
               "http://localhost:4200",
               "https://todolist-angular-tau.vercel.app",
               "https://todolist-angular-tau-vercel.app",
               "https://badmintonauto.vercel.app",
               "https://todolist-angular.vercel.app"
           )
           .AllowAnyHeader()
           .AllowAnyMethod()
           .AllowCredentials()
           .WithExposedHeaders("Content-Disposition")
       );
});

// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var jwtSecret = builder.Configuration["JWT_SECRET"];
if (string.IsNullOrWhiteSpace(jwtSecret) || Encoding.UTF8.GetByteCount(jwtSecret) < 32)
    throw new InvalidOperationException("Configure JWT_SECRET with at least 32 bytes.");
var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret));
builder.Services.AddSingleton(signingKey);
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<LoginCodes>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("auth", (HttpContext ctx) =>
        RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 15, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddDataProtection();
builder.Services.AddScoped<TfsConnections>();
builder.Services.AddHttpClient<TfsReportService>(client =>
{
    client.BaseAddress = new Uri("https://tfs.tmtco.dev/TMT01Collection/");
    client.Timeout = TimeSpan.FromSeconds(25);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = signingKey,
        ValidateIssuer = false,
        ValidateAudience = false
    };
});

var app = builder.Build();

// Apply CORS to successful and error responses.
app.UseRouting();
app.UseCors("CorsPolicy");
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var databaseUnavailable = exception is MongoException || exception is TimeoutException;
    context.Response.StatusCode = databaseUnavailable
        ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new
    {
        status = false,
        errorMessage = databaseUnavailable
            ? "The database is temporarily unavailable. Please try again later."
            : "Something went wrong. Please try again later."
    });
}));

// Add this line to serve static files (for Swagger UI)
app.UseStaticFiles();

// Always enable Swagger in all environments for this project
app.UseSwagger();
app.UseSwaggerUI();

// Add health check endpoint
app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = async (context, report) =>
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync($"{{\"status\": \"{report.Status}\", \"version\": \"1.0.0\"}}");
    }
});

// Simple ping endpoint for Render health checks
app.MapGet("/ping", () => "pong");

// In production, Render handles HTTPS, so we don't need to redirect
if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    var endpoint = context.GetEndpoint();
    if (context.User.Identity?.IsAuthenticated == true &&
        endpoint?.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>() != null &&
        endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() == null)
    {
        var id = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var version = context.User.FindFirst("session_version")?.Value ?? "0";
        var requireOtp = context.RequestServices.GetRequiredService<LoginCodes>().Enabled;
        var db = context.RequestServices.GetRequiredService<MongoDBService>();
        if (id == null || (requireOtp && context.User.FindFirst("email_otp")?.Value != "yes") ||
            (await db.GetUserById(id))?.SessionVersion.ToString() != version)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }
    await next();
});

app.MapControllers();
app.MapHub<ToDoList_FS.Hubs.CourtHub>("/courtHub");

app.Run();
