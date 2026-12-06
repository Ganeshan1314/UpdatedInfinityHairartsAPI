using InfinityHairartsAPI.Services;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

// Cloudflare Tunnel: recognize the original HTTPS scheme from the local proxy.
// Retain the default trusted loopback proxies/networks; do not trust arbitrary proxies.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
});

if (builder.Configuration.GetValue("FileLogging:Enabled", true))
{
    DailyFileLogWriter.Configure(builder.Configuration);
    builder.Logging.AddProvider(new DailyFileLoggerProvider(builder.Configuration));

    AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
    {
        if (eventArgs.ExceptionObject is Exception exception)
        {
            DailyFileLogWriter.Write(
                LogLevel.Critical,
                "InfinityHairartsAPI.Process",
                default,
                "An unhandled process exception terminated the API.",
                exception);
        }
    };

    TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
    {
        DailyFileLogWriter.Write(
            LogLevel.Error,
            "InfinityHairartsAPI.BackgroundTask",
            default,
            "An unobserved background task exception occurred.",
            eventArgs.Exception);
    };
}

builder.Services.AddControllers();
// Compress JSON responses. Large uncompressed responses (the service list, the appointment times)
// were the ones lost between the server and Cloudflare; compressed they are several times smaller.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddClientErrorReporting();
builder.Services.AddSignInRateLimits();

// CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowIonic", policy =>
    {
        policy
            .WithOrigins(
                "http://localhost:8100",
                "http://localhost",
                "https://localhost",
                "capacitor://localhost",
                "ionic://localhost",
                "https://infinityhairarts.com",
                "https://www.infinityhairarts.com"
            )
            .AllowAnyHeader()
            .AllowAnyMethod()
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10))
            .AllowCredentials();
    });
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();
builder.Services.AddScoped<LoginService>();
builder.Services.AddLocationCatalog();
builder.Services.AddScoped<SalonOwnerAuthenticationService>();
builder.Services.AddScoped<ISalonOwnerAuthenticationService>(services => services.GetRequiredService<SalonOwnerAuthenticationService>());
builder.Services.AddSalonOwnerPersistentSignIn(builder.Configuration, builder.Environment);
SuperAdminAuthentication.Register(builder.Services);
builder.Services.AddScoped<SalonOwnerDashboardService>();
builder.Services.AddScoped<SalonOwnerServicesReader>();
builder.Services.AddScoped<SalonOwnerServicesWriter>();
builder.Services.AddScoped<SalonOwnerAppointmentsReader>();
builder.Services.AddScoped<BookingQrService>();
builder.Services.AddScoped<SalonTimingAvailability>();
builder.Services.Configure<BookingReminderOptions>(builder.Configuration.GetSection("Notifications"));
builder.Services.AddSingleton<NotificationRepository>();
builder.Services.AddSingleton<FirebasePushNotificationSender>();
builder.Services.AddHostedService<BookingReminderWorker>();
builder.Services.AddSingleton<OwnerBookingNotificationStore>();
builder.Services.AddSingleton<IOwnerBookingPushSender>(services => services.GetRequiredService<FirebasePushNotificationSender>());
builder.Services.AddHostedService<OwnerBookingPushWorker>();

builder.Services.AddDistributedMemoryCache();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<CustomerSessionRegistry>();
builder.Services.AddSingleton<CustomerTokenService>();
builder.Services.AddHostedService<CustomerAccountDeletionWorker>();

var sessionIdleTimeoutMinutes = builder.Configuration.GetValue<int?>("Session:IdleTimeoutMinutes") ?? 30;
if (sessionIdleTimeoutMinutes <= 0)
{
    throw new InvalidOperationException("Session:IdleTimeoutMinutes must be greater than zero.");
}

builder.Services.AddSession(options =>
{
    // Server-side, sliding expiration. The session data is removed after the
    // configured period of inactivity, even if the browser still has a cookie.
    options.IdleTimeout = TimeSpan.FromMinutes(sessionIdleTimeoutMinutes);
    options.Cookie.Name = ".InfinityHairArts.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SameSite = builder.Environment.IsDevelopment()
        ? SameSiteMode.Lax
        : SameSiteMode.None;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
});

var app = builder.Build();

// Process the original request scheme before changing the remote IP or redirecting to HTTPS.
app.UseForwardedHeaders();

// Resolve the visitor's address before the remaining middleware runs.
app.UseCloudflareVisitorAddress();
app.UseSecurityHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseMiddleware<GlobalExceptionLoggingMiddleware>();
app.UseResponseCompression();

app.UseProtectedSwagger();

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

Directory.CreateDirectory(Path.Combine(app.Environment.ContentRootPath, "CustomerImages"));
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(Path.Combine(app.Environment.ContentRootPath, "CustomerImages")),
    RequestPath = "/CustomerImages"
});
app.UseServiceImages();
app.UseSalonImages();

app.UseRouting();

app.UseCors("AllowIonic");
app.UseRateLimiter();
app.UseMiddleware<SuperAdminRequestMiddleware>();

app.UseSession();
app.UseMiddleware<CustomerBearerMiddleware>();
app.UseMiddleware<CustomerApiSessionMiddleware>();
app.UseMiddleware<SalonOwnerSessionMiddleware>();

app.UseAuthorization();

app.MapControllers();

app.Run();
