public sealed class AppConfig
{
    public required ConnStrings ConnectionStrings { get; init; } = new();
    public required OnboardingConfig Onboarding { get; init; } = new();
}


public sealed class ConnStrings
{
    public string? Licensing { get; set; }
    public string? Multitenant { get; set; }
    public string? SourceTenant { get; set; }

}


public sealed class OnboardingConfig
{
    public string? SourceTenantDb { get; set; }
    public bool CopyMasterData { get; set; } = true;
    public bool LoadSeedData { get; set; } 
    public List<string>? MasterTables { get; set; }
    public List<TenantConfig>? Tenants { get; set; }
}


public sealed class TenantConfig
{
    public string? TenantKey { get; set; }
    public string? CustomerName { get; set; }
    public string? CompanyEmail { get; set; }
    public string? AdminEmail { get; set; }
    public string AdminFirstName { get; set; }
    public string AdminLastName { get; set; }
    public string? AdminPassword { get; set; }
    public string? LicensePlan { get; set; }
    public string? Website { get; set; }
    public string? RenewalFrequency { get; set; }
    public int Seats { get; set; } = 1;
    public decimal? InitialCost { get; set; }
    public DateTime? ExpiresOn { get; set; }
    public  List<LicenseTypeConfig> LicenseType { get; set; }
}

public sealed class LicenseTypeConfig
{
    
    public string LicenseType { get; set; }
    // Onboarding:LicenseType:NumberOfLicenses
    public int NumberOfLicenses { get; set; }
    // Onboarding:LicenseType:LicensePrice
    public decimal LicensePrice { get; set; } 
}
public static class AppConfigValidator
{
    public static void ValidateOrThrow(AppConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.ConnectionStrings.Licensing))
            throw new("ConnectionStrings:Core is required");
        if (string.IsNullOrWhiteSpace(cfg.ConnectionStrings.Multitenant))
            cfg.ConnectionStrings.Multitenant = cfg.ConnectionStrings.Multitenant;
        if (string.IsNullOrWhiteSpace(cfg.ConnectionStrings.SourceTenant))
            throw new("Onboarding:SourceTenantDb is required");
        if (cfg.Onboarding.MasterTables is null || cfg.Onboarding.MasterTables.Count == 0)
            throw new("Onboarding:MasterTables must have at least one table (even if CopyMasterData is false)");
        if (cfg.Onboarding.Tenants is null || cfg.Onboarding.Tenants.Count == 0)
            throw new("Onboarding:Tenants is empty");
        foreach (var t in cfg.Onboarding.Tenants)
        {
            if (string.IsNullOrWhiteSpace(t.TenantKey)) throw new("TenantKey is required");
            if (!Utils.IsSafeTenantKey(t.TenantKey!)) throw new($"Invalid TenantKey '{t.TenantKey}'. Allowed: [a-z0-9-] up to 64 chars");
            if (string.IsNullOrWhiteSpace(t.CustomerName)) throw new("CustomerName is required");
            if (string.IsNullOrWhiteSpace(t.CompanyEmail)) throw new("CompanyEmail is required");
        }
    }
}