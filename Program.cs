using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


var builder = Host.CreateApplicationBuilder(args);


builder.Configuration
.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
.AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
#if DEBUG
.AddUserSecrets(typeof(Program).Assembly, optional: true)
#endif
.AddEnvironmentVariables()
.AddCommandLine(args);


builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });


var cfg = builder.Configuration.Get<AppConfig>() ?? throw new("Invalid configuration");
AppConfigValidator.ValidateOrThrow(cfg);


var logger = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; })).CreateLogger("TenantOnboarder");


var singleTenantKey = builder.Configuration["tenantKey"]; // optional CLI filter: --tenantKey=acme
var tenants = cfg.Onboarding.Tenants ?? new();
if (!string.IsNullOrWhiteSpace(singleTenantKey))
    tenants = tenants.Where(t => string.Equals(t.TenantKey, singleTenantKey, StringComparison.OrdinalIgnoreCase)).ToList();


if (tenants.Count == 0)
{
    logger.LogWarning("No tenants to process. Configure Onboarding:Tenants or pass --tenantKey=<key>.");
    return;
}


foreach (var t in tenants)
{
    var runId = Guid.NewGuid();
    logger.LogInformation("Starting onboarding {runId} for {tenantKey}", runId, t.TenantKey);


    try
    {
        var result = await Provisioning.OnboardAsync(cfg, t, runId, logger);
        logger.LogInformation("SUCCESS TenantId={TenantId} Db={Db} OwnerUserId={UserId}", result.TenantId, result.DbName, result.OwnerUserId);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "FAILED onboarding for {tenantKey}", t.TenantKey);
    }
}