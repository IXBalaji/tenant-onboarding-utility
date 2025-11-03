using Microsoft.Extensions.Logging;
using MySqlConnector;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

public static class Provisioning
{
    public sealed record Result(string TenantId, string DbName, string OwnerUserId);
    public sealed record TenantSeedResult(long LicenseTypeId, long UserId, long AdminRoleId, int ActivitiesGranted);

    public static async Task<Result> OnboardAsync(AppConfig cfg, TenantConfig t, Guid runId, ILogger logger)
    {
        logger.LogInformation("Starting onboarding for tenant {TenantKey} (RunId={RunId})", t.TenantKey, runId);

        // sanitize DB name (keeps your behavior but safe for MySQL)
        var dbName = SafeDbName(t.TenantKey!);

        // Verify the DB name is not already in use on the server to avoid any data loss
        await using (var adminCheck = new MySqlConnection(cfg.ConnectionStrings.SourceTenant))
        {
            await adminCheck.OpenAsync();
            await EnsureDbNameIsAvailableAsync(adminCheck, dbName, cfg.Onboarding.SourceTenantDb);
        }

        await using var lic = new MySqlConnection(cfg.ConnectionStrings.Licensing);
        await lic.OpenAsync();

        // serialize by tenant key
        var lockKey = $"onboard:{t.TenantKey}";
        var gotLock = await Scalar<int?>(lic, "SELECT GET_LOCK(@k, 30);", P("@k", lockKey)) ?? 0;
        if (gotLock != 1) throw new InvalidOperationException("Could not acquire onboarding lock.");

        // vars used for compensation - Updated to support multiple license types
        long customerId = 0, licTenantID = 0;
        string? multiTenantId = null, aspnetuserId = null;
       
        var licenses = new List<licenses>();

        try
        {
            // ----------------- LICENSING (single tx) -----------------
            logger.LogInformation("🔧 [Licensing Phase] Creating customer and license records for {TenantKey}", t.TenantKey);

            await using var tx = await lic.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            try
            {
                var createdUtc = DateTime.UtcNow.Date;
                var (startDate, expiresOn) = Utils.ComputeTerm(t.RenewalFrequency, createdUtc, inclusiveEnd: true);

                await Exec(lic, tx, @" INSERT INTO customers (Customer, Email, Website, Status, RenewalFrequency)
                                       VALUES (@Customer, @Email, @Website, @Status, @RenewalFrequency);",
                    P("@Customer", t.CustomerName!),
                    P("@Email", t.CompanyEmail!),
                    P("@Website", t.Website ?? (object)DBNull.Value),
                    P("@Status", "ACTIVE"),
                    P("@RenewalFrequency", t.RenewalFrequency));

                customerId = await Scalar<long?>(lic, tx, "SELECT LAST_INSERT_ID();") ?? 0;

                await Exec(lic, tx, @"
                    INSERT INTO tenants (Tenant, Status, CustomerID, InitialCost, StartDate, ExpiresOn) 
                    VALUES (@Tenant, @Status, @CustomerID, @InitialCost, @StartDate, @ExpiresOn);",
                    P("@Tenant", t.TenantKey!),
                    P("@Status", "ACTIVE"),
                    P("@CustomerID", customerId),
                    P("@InitialCost", t.InitialCost ?? 0m),
                    P("@StartDate", startDate),
                    P("@ExpiresOn", expiresOn));

                licTenantID = await Scalar<long?>(lic, tx, "SELECT LAST_INSERT_ID();") ?? 0;

                // Create license types and corresponding customer licenses
                foreach (var lt in t.LicenseType)
                {
                    // Create license type
                    await Exec(lic, tx, @" INSERT INTO licensetypes (Type, NumberOfLicenses, CustomerID, TenantID, Price)
                                           VALUES (@type, @NumberOfLicenses, @CustomerID, @TenantID, @Price);",
                                    P("@type", lt.LicenseType),
                                    P("@NumberOfLicenses", lt.NumberOfLicenses),
                                    P("@CustomerID", customerId),
                                    P("@TenantID", licTenantID),
                                    P("@Price", lt.LicensePrice)
                    );

                    var licenseTypeId = await Scalar<long?>(lic, tx, "SELECT LAST_INSERT_ID();") ?? 0;
                   

                    // Generate unique token for this license type
                    var uniqueToken = Guid.NewGuid().ToString();

                    // Create customer license for this license type
                    await Exec(lic, tx, @"
                        INSERT INTO customerlicenses (LicenseTypeID, UniqueToken, Active, StartDate, ExpiresOn, Price)
                        VALUES (@LicenseTypeID, @UniqueToken, @Active, @StartDate, @ExpiresOn, @Price);",
                        P("@LicenseTypeID", licenseTypeId),
                        P("@UniqueToken", uniqueToken),
                    P("@Active", 0),
                        P("@StartDate", startDate),
                        P("@ExpiresOn", expiresOn),
                        P("@Price", lt.LicensePrice));

                    var customerLicenseId = await Scalar<long?>(lic, tx, "SELECT LAST_INSERT_ID();") ?? 0;

                    licenses.Add(new licenses { licenseTypeId=licenseTypeId, customerLicenseId= customerLicenseId, UniqueToken = uniqueToken});

                    logger.LogInformation("Created license type {LicenseType} (ID: {LicenseTypeId}) and customer license (ID: {CustomerLicenseId}) with token {UniqueToken}",
                        lt.LicenseType, licenseTypeId, customerLicenseId, uniqueToken);
                }

                logger.LogInformation("[Licensing Phase] Committed successfully for tenant {TenantKey} with {LicenseCount} license types",
                    t.TenantKey, licenses.Count);

                await tx.CommitAsync();

            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                // don't swallow – bail out and let compensation handle nothing (since nothing else was written)
                logger.LogError(ex, "[Licensing Phase] Rolled back for tenant {TenantKey}", t.TenantKey);
                throw;
            }

            // ----------------- MULTITENANT (single tx) -----------------
            logger.LogInformation("[Multitenant Phase] Starting for tenant {TenantKey}", t.TenantKey);
            await using var multitenant = new MySqlConnection(cfg.ConnectionStrings.Multitenant);
            await multitenant.OpenAsync();

            multiTenantId = Guid.NewGuid().ToString();
            aspnetuserId = Guid.NewGuid().ToString();
            await using var mtx = await multitenant.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            try
            {


                var norm = t.AdminEmail!.Trim().ToUpperInvariant();
                var securityStamp = Guid.NewGuid().ToString();
                var concurrencyStamp = Guid.NewGuid().ToString();

                string? passwordHash = null;
                if (!string.IsNullOrWhiteSpace(t.AdminPassword))
                {
                    var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<object>();
                    passwordHash = hasher.HashPassword(new object(), t.AdminPassword);
                }

                await Exec(multitenant, mtx, @"
                    INSERT INTO aspnetusers
                     ( Id,FirstName, LastName, Title,
                      UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed,
                      PasswordHash, SecurityStamp, ConcurrencyStamp,
                      PhoneNumber, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnd, LockoutEnabled,
                      AccessFailedCount, IsDeleted, PasswordExpired, PasswordResetToken, ResetTokenExpires)
                    VALUES
                     (@Id, @FirstName, @LastName, @Title,
                      @UserName, @NormUserName, @Email, @NormEmail, 0,
                      @PasswordHash, @SecurityStamp, @ConcurrencyStamp,
                      NULL, 0, 0, NULL, 1,
                      0, 0, 0, NULL, NULL);",
                    P("@Id", aspnetuserId),
                    P("@FirstName", string.Empty),
                    P("@LastName", string.Empty),
                    P("@Title", string.Empty),
                    P("@UserName", t.AdminEmail!),
                    P("@NormUserName", norm),
                    P("@Email", t.AdminEmail!),
                    P("@NormEmail", norm),
                    P("@PasswordHash", (object?)passwordHash ?? DBNull.Value),
                    P("@SecurityStamp", securityStamp),
                    P("@ConcurrencyStamp", concurrencyStamp));

                await Exec(multitenant, mtx, @"
                    INSERT INTO tenants (Id, Name, DisplayName, LicensingTenantID, LicensingApiKey)
                    VALUES (@Id,@Name, @DisplayName, @LicTenantID, @LicApiKey);",
                    P("@Id", multiTenantId),
                    P("@Name", t.TenantKey!),
                    P("@DisplayName", t.CustomerName),
                    P("@LicTenantID", licTenantID),
                    P("@LicApiKey", null));

                await Exec(multitenant, mtx, @"
                    INSERT INTO usertenants (UserId, TenantId)
                    VALUES (@UserId, @TenantId);",
                    P("@UserId", aspnetuserId),
                    P("@TenantId", multiTenantId));

                await mtx.CommitAsync();
                logger.LogInformation("[Multitenant Phase] Completed for {TenantKey}", t.TenantKey);
            }
            catch (Exception ex)
            {
                await mtx.RollbackAsync();
                logger.LogError(ex, " [Multitenant Phase] Rolled back for tenant {TenantKey}", t.TenantKey);
                throw;
            }

            // ----------------- CREATE + SEED TENANT DB -----------------

            logger.LogInformation("[Tenant DB Phase] Creating and seeding tenant database {DbName} for {CustomerName}", dbName, t.CustomerName);
            await using var sourceTenant = new MySqlConnection(cfg.ConnectionStrings.SourceTenant);
            await sourceTenant.OpenAsync();

            try
            {
                await Retry.Run(async () =>
                {
                    await SchemaClone.CloneTableSchemasAsync(sourceTenant, cfg.Onboarding.SourceTenantDb!, dbName);

                    if (cfg.Onboarding.CopyMasterData)
                        await SchemaClone.SeedMasterTablesAsync(sourceTenant, cfg.Onboarding.SourceTenantDb!, dbName,
                            cfg.Onboarding.MasterTables!);

                    await using var tenantConn = await OpenTenantAsync(cfg.ConnectionStrings.SourceTenant!, dbName);
                    logger.LogInformation("[Seed Phase] Seeding tenant data...");

                    
                    await SeedTenantDataAsync(tenantConn, t, cfg, aspnetuserId!, licenses);
                    logger.LogInformation("[Seed Phase] Tenant data seeded successfully.");

                    if (cfg.Onboarding.LoadSeedData)
                    {
                        logger.LogInformation("🌾 [Baseline Phase] Loading baseline Verax data...");
                        await SeedBaselineVeraxDataAsync(tenantConn);
                        logger.LogInformation("🌾 [Baseline Phase] Baseline Verax data loaded successfully.");
                    }
                });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Schema/Seed Phase] Failed for tenant {TenantKey}. Dropping DB.", t.TenantKey);
                // drop DB if we created it
                await Exec(sourceTenant, $"DROP DATABASE IF EXISTS `{dbName}`;");

                // COMPENSATION: remove multitenant + licensing rows we just created
                await CompensateAsync(cfg, customerId, licTenantID, licenses, multiTenantId, aspnetuserId, dbName, logger);

                throw new InvalidOperationException("Tenant schema/seed failed.", ex);
            }

            // Success
            logger.LogInformation("Tenant {TenantKey} onboarded successfully. DB={DbName}, TenantId={TenantId}, aspnetuserId={aspnetuserId}.", t.TenantKey, dbName, multiTenantId, aspnetuserId);
            return new Result(licTenantID.ToString(), dbName, null);
        }
        catch
        {
            // if failure before tenant DB phase (or compensation already done), still ensure lock release in finally
            throw;
        }
        finally
        {
            _ = await Scalar<int?>(lic, "SELECT RELEASE_LOCK(@k);", P("@k", lockKey));
        }
    }
    // ----------------- Tenant seed (improved LicenseType & customerlicenses logic + securityactivitytypes) -----------------
    public static async Task<TenantSeedResult> SeedTenantDataAsync(MySqlConnection tenantConn, TenantConfig t, AppConfig cfg, string aspnetuserId, List<licenses> licenses)
    {
        if (tenantConn is null) throw new ArgumentNullException(nameof(tenantConn));
        if (string.IsNullOrWhiteSpace(aspnetuserId)) throw new ArgumentException("aspnetuserId is required", nameof(aspnetuserId));
        if (t is null) throw new ArgumentNullException(nameof(t));
        if (cfg is null) throw new ArgumentNullException(nameof(cfg));
        if (string.IsNullOrWhiteSpace(t.AdminEmail)) throw new ArgumentException("AdminEmail is required on TenantConfig", nameof(t));

        await using var tx = await tenantConn.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        long licenseTypeId = 0;

        // Loop through all license types in TenantConfig
        foreach (var lt in t.LicenseType)
        {
            if (lt is null || string.IsNullOrWhiteSpace(lt.LicenseType))
                continue;

            var existingId = await Scalar<long?>(tenantConn, tx,
                "SELECT `LicenseTypeID` FROM `licensetypes` WHERE `Type`=@type LIMIT 1;",
                P("@type", lt.LicenseType)) ?? 0;

            if (existingId == 0)
            {
                await Exec(tenantConn, tx, @"
            INSERT INTO licensetypes (Type) VALUES (@Type);",
                    P("@Type", lt.LicenseType));

                existingId = await Scalar<long?>(tenantConn, tx, "SELECT LAST_INSERT_ID();") ?? 0;
            }

            // Use the first inserted or existing ID for admin user binding
            if (licenseTypeId == 0)
                licenseTypeId = existingId;
        }

        // ================= SECURITY ACTIVITIES TYPES =================
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "Scripts", "securityactivitytypes.sql");
       
         await ScriptRunner.ExecuteSqlScriptAsync(tenantConn, tx, scriptPath);

        const string deptName = "Admin";
        const string deptDesc = "Admin";

        long departmentId = await Scalar<long?>(tenantConn, tx,
            "SELECT DepartmentID FROM departments WHERE Department=@d LIMIT 1;", P("@d", deptName)) ?? 0;

        if (departmentId == 0)
        {
            await Exec(tenantConn, tx,
                "INSERT INTO departments (`DepartmentID`,`Department`, `DESCRIPTION`, `ACTIVE`) VALUES (1,@dep, @desc, 1);",
                P("@dep", deptName), P("@desc", deptDesc));

            departmentId = 1;
        }

        long userId = await Scalar<long?>(tenantConn, tx,
            "SELECT UserID FROM `users` WHERE ContactEmail=@Email OR Username=@UserName LIMIT 1;",
            P("@Email", t.AdminEmail!), P("@UserName", t.AdminEmail!)) ?? 0;

        if (userId == 0)
        {
            await Exec(tenantConn, tx, @"
                    INSERT INTO `users` (`UserID`,
                        `FirstName`, `LastName`, `Username`, `ContactEmail`, `Title`,
                        `DepartmentID`, `Address1`, `Address2`, `City`, `State`, `Zip`,
                        `Country`, `CarrierID`, `Cell`, `OfficePhone`, `OfficeFax`, `Extension`,
                        `CellNotify`, `EmailNotify`, `HourlyRate`, `ReportsTo`, `DefaultIndirectLabor`,
                        `StartDate`, `EmploymentType`, `PayrollType`,
                        `UniqueToken`, `AspNetUserId`, `LicenseTypeID`)
                    VALUES (1,
                        @FirstName, @LastName, @UserName, @ContactEmail, @Title,
                        @DepartmentID, @Address1, @Address2, @City, @State, @Zip,
                        @Country, @CarrierID, @Cell, @OfficePhone, @OfficeFax, @Extension,
                        @CellNotify, @EmailNotify, @HourlyRate, @ReportsTo, @DefaultIndirectLabor,
                        @StartDate, @EmploymentType, @PayrollType,
                        @UniqueToken, @AspNetUserID, @LicenseTypeID);",
                P("@FirstName", t.AdminFirstName ?? string.Empty),
                P("@LastName", t.AdminLastName ?? string.Empty),
                P("@UserName", t.AdminEmail!),
                P("@ContactEmail", t.AdminEmail!),
                P("@Title", string.Empty),

                P("@DepartmentID", departmentId),
                P("@Address1", DBNull.Value), P("@Address2", DBNull.Value),
                P("@City", DBNull.Value), P("@State", DBNull.Value), P("@Zip", DBNull.Value),
                P("@Country", DBNull.Value), P("@CarrierID", DBNull.Value), P("@Cell", DBNull.Value),
                P("@OfficePhone", DBNull.Value), P("@OfficeFax", DBNull.Value), P("@Extension", DBNull.Value),

                P("@CellNotify", 0), P("@EmailNotify", 1),
                P("@HourlyRate", DBNull.Value), P("@ReportsTo", DBNull.Value), P("@DefaultIndirectLabor", 0),

                P("@StartDate", DateTime.UtcNow.Date),
                P("@EmploymentType", DBNull.Value), P("@PayrollType", DBNull.Value),

                P("@UniqueToken", licenses[0].UniqueToken),
                P("@AspNetUserID", aspnetuserId),
                P("@LicenseTypeID", licenseTypeId));

            userId = 1;
        }

        long adminRoleId = await Scalar<long?>(tenantConn, tx,
            "SELECT RoleID FROM securityroles WHERE Role='Administrator' LIMIT 1;") ?? 0;

        if (adminRoleId == 0)
        {
            await Exec(tenantConn, tx, @" INSERT INTO securityroles (Role, Description)
                                              VALUES ('Administrator', 'Responsible for software user administration.');");
            adminRoleId = await Scalar<long?>(tenantConn, tx, "SELECT LAST_INSERT_ID();") ?? 0;
        }

        await Exec(tenantConn, tx, @" INSERT IGNORE INTO securityuserroles (UserID, RoleID) VALUES (@UserID, @RoleID);",
            P("@UserID", userId), P("@RoleID", adminRoleId));

        // grant ALL activities (SINGLE statement, multi-stmt removed)
        await Exec(tenantConn, tx, @"
                INSERT INTO securityroleactivities (RoleID, ActivityID)
                SELECT @RoleID, sa.ActivityID
                FROM securityactivities sa
                ON DUPLICATE KEY UPDATE Granted=VALUES(Granted);",
            P("@RoleID", adminRoleId));

        await tx.CommitAsync();

        var totalGranted = await Scalar<int?>(tenantConn,
        "SELECT COUNT(*) FROM securityroleactivities WHERE RoleID=@RoleID AND Granted=1;", P("@RoleID", adminRoleId)) ?? 0;

        return new TenantSeedResult(licenseTypeId, userId, adminRoleId, totalGranted);
    }

    public static async Task SeedBaselineVeraxDataAsync(MySqlConnection tenantConn)
    {
        if (tenantConn is null) throw new ArgumentNullException(nameof(tenantConn));

        await Exec(tenantConn, "SET FOREIGN_KEY_CHECKS=0;");
        await using var tx = await tenantConn.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            // local helper that executes within the same transaction using Retry like your Exec()
            static async Task ExecTx(MySqlConnection c, MySqlTransaction t, string sql)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = t;
                cmd.CommandText = sql;
                cmd.CommandTimeout = 120;
                await Retry.Run(() => cmd.ExecuteNonQueryAsync());
            }

            // 1) ACCOUNTS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO accounts (AccountID, Name, Category, Classification, Description, CurrencyID)
            VALUES (1, 'verax_account', 'Asset', 'Asset', 'Verax system placeholder account', 1)
            ON DUPLICATE KEY UPDATE AccountID = VALUES(AccountID);");

            // 2) CARRIERS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO carriers (CarrierID, carrier, gateway)
            VALUES (1, 'verax_carrier', '@verax.system')
            ON DUPLICATE KEY UPDATE CarrierID = VALUES(CarrierID);");

            // 3) CUSTOMERS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO customers (CustomerID, Customer)
            VALUES (1, 'verax_customer')
            ON DUPLICATE KEY UPDATE CustomerID = VALUES(CustomerID);");

            // 4) VENDORS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO vendors (VendorID, Vendor, Active, CurrencyID)
            VALUES (1, 'verax_vendor', 1, 1)
            ON DUPLICATE KEY UPDATE VendorID = VALUES(VendorID);");


            // 5) WORKCENTERS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO workcenters (WorkcenterID, Workcenter, Name,Description,DepartmentID,Status)
            VALUES (1, 'VERAX_WC','verax_workcenter','Verax system placeholder workcenter', 1,1)
            ON DUPLICATE KEY UPDATE WorkcenterID = VALUES(WorkcenterID);");

            // 6) PRODUCTLINES
            await ExecTx(tenantConn, tx, @"
            INSERT INTO productlines (ProductlineID, Productline, Description, AssetAccountID, ExpenseAccountID, IncomeAccountID, Active, ProcurementType)
            VALUES (1, 'V_PL', 'Verax system placeholder product line', 1, 1, 1, 1, 'Purchased')
            ON DUPLICATE KEY UPDATE ProductlineID = VALUES(ProductlineID);");

            // 7) BILLINGTYPES
            await ExecTx(tenantConn, tx, @"
            INSERT INTO billingtypes (TypeID, Type, AccountID)
            VALUES (1, 'verax_billing_type', 1)
            ON DUPLICATE KEY UPDATE TypeID = VALUES(TypeID);");

            // 8) FACILITIES
            await ExecTx(tenantConn, tx, @"
            INSERT INTO facilities (FacilityID, Facility, CustomerID, Description, Status, CurrencyID)
            VALUES (1, 'verax_facility', 1, 'Verax system placeholder facility', 'Active', 1)
            ON DUPLICATE KEY UPDATE FacilityID = VALUES(FacilityID);");

            // 9) OPERATIONS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO operations (OperationID, Operation, Description, DefaultWorkcenterID, DefaultVendorID)
            VALUES (1, 'verax_operation', 'Verax system operation', 1, 1)
            ON DUPLICATE KEY UPDATE OperationID = VALUES(OperationID);");

            // 10) STOCKLOCATIONS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO stocklocations (StockLocationID, Name,Type,Description,Active, DepartmentID)
            VALUES (1, 'verax_stock_location','system','Verax system placeholder stock location', 1,1)
            ON DUPLICATE KEY UPDATE StockLocationID = VALUES(StockLocationID);");



            // 11) WIPLOCATIONS
            await ExecTx(tenantConn, tx, @"
            INSERT INTO wiplocations (WIPLocationID, Name,Type,Description,Active, DepartmentID)
            VALUES (1, 'verax_wip_location','system','Verax system placeholder wip location', 1,1)
            ON DUPLICATE KEY UPDATE WIPLocationID = VALUES(WIPLocationID);");

            // 12) ITEMTYPES
            await ExecTx(tenantConn, tx, @"
            INSERT INTO itemtypes (ItemTypeID, ItemType, itemTypeCode)
            VALUES (1, 'verax_item_type', 'VERAX')
            ON DUPLICATE KEY UPDATE ItemTypeID = VALUES(ItemTypeID);");

            // 13) itemtypelinks
            await ExecTx(tenantConn, tx, @"
            INSERT INTO itemtypelinks (ItemTypeLinkID, ItemTypeID, ProductLineID)
            VALUES (1, 1,1)
            ON DUPLICATE KEY UPDATE ItemTypeLinkID = VALUES(ItemTypeLinkID);");

            // 14) JOBTYPES
            await ExecTx(tenantConn, tx, @"
            INSERT INTO jobtypes (JobTypeID, Type,Service)
            VALUES (1, 'verax_job_type',0)
            ON DUPLICATE KEY UPDATE JobTypeID = VALUES(JobTypeID);");

            // 15) AUTOGENERATE — seed with blank LastValue (idempotent)
            await ExecTx(tenantConn, tx, @"
                INSERT INTO `autogenerate` (`AutoGenerateID`, `Type`, `LastValue`)
                VALUES
                    (1, 'Service Order', '0'),
                    (2, 'Check Number', '0'),
                    (3, 'Purchase Requisition', '0'),
                    (4, 'Purchase Order', '0'),
                    (5, 'Jobs', '0')
                ON DUPLICATE KEY UPDATE
                    `Type` = VALUES(`Type`),
                    `LastValue` = VALUES(`LastValue`);");

            // 16) FILECATEGORIES — seed default record (idempotent)
            await ExecTx(tenantConn, tx, @"
                INSERT INTO `filecategories` (`FileCategoryID`, `Category`, `Subcategory`, `Description`)
                VALUES (1, 'Miscellaneous', '', 'Empty Procedure for a Service Task')
                ON DUPLICATE KEY UPDATE 
                    `Category` = VALUES(`Category`),
                    `Subcategory` = VALUES(`Subcategory`),
                    `Description` = VALUES(`Description`);
            ");

            // 17) SALESPROCESSES — base sales process template
            await ExecTx(tenantConn, tx, @" INSERT INTO salesprocesses (SalesProcessesID, Name, CreatedBy, UpdatedBy, status, CreatedOn, UpdatedOn)
                VALUES (1, 'Sales Process Template', 1, NULL, 1, NOW(), NULL)
                ON DUPLICATE KEY UPDATE
                    Name = VALUES(Name),
                    status = VALUES(status),
                    UpdatedOn = NOW();
                ");

            // 18) SALESPROCESSSTEPS — default steps for the sales process
            await ExecTx(tenantConn, tx, @"
                INSERT INTO salesprocesssteps (SalesProcessStepID, CreatedBy, UpdatedBy, SalesProcessID, Step, WinPercent, DurationInDays, Description)
                VALUES
                    (279, 1, NULL, 1, 'New Prospect', 10.00, 30, 'New Prospect'),
                    (280, 1, NULL, 1, 'Development', 25.00, 30, 'Development'),
                    (281, 1, NULL, 1, 'Quoting', 35.00, 30, 'Quoting'),
                    (282, 1, NULL, 1, 'Negotiation', 55.00, 30, 'Negotiation')
                ON DUPLICATE KEY UPDATE
                    Step = VALUES(Step),
                    WinPercent = VALUES(WinPercent),
                    DurationInDays = VALUES(DurationInDays),
                    Description = VALUES(Description);
                ");

            // -------- NEW: settings seeding (idempotent + canonical updates) --------
            var settings = new (string Key, string Value, string Description, string Type, int AccountSetting)[]
            {
            ("Accounting Calender Year", "true", "Indicates if the accounting follows a calender year. If false, it means it has a fiscal year", "Boolean", 1),
            ("Accounting Year End", "December-31", "End date of the Annual Accounting Period", "DateM", 1),
            ("Accounting Year Start", "January-01", "Start date of the Annual Accounting Period", "DateM", 1),
            ("Accounting: Accounts Payable", "1", "Account in the general ledger that is used as for payable accounts.", "Account ID", 1),
            ("Accounting: Accounts Payable Discounts", "1", "Account in the general ledger that is used for discounts and rebates taken against payable accounts.", "Account ID", 1),
            ("Accounting: Accounts Payable Variance", "[\"1\"]", "Accounts in the general ledger that is used for recording variances.", "Account ID List", 1),
            ("Accounting: Accrued Payables / PO clearing", "1", "Account in the general ladger that is ised to accrue payables", "Account ID", 1),
            ("Accounting: Advances on Contracts", "1", "Account in the general ledger that is used for recording advances on contracts.", "Account ID", 1),
            ("Accounting: AP Accounts", "[\"1\"]", "Accounts in the general ledger that represent ap accounts.", "Account ID List", 1),
            ("Accounting: AP Check Template", "tarus", "The template used to generate company checks.", "String", 1),
            ("Accounting: AR Accounts", "[\"1\"]", "Accounts in the general ledger that represent ar accounts.", "Account ID List", 1),
            ("Accounting: AR Write Off Accounts", "[\"1\"]", "Accounts in the general ledger that represent ar write off accounts", "Account ID List", 1),
            ("Accounting: Credit Card Clearing Asset", "1", "Account in the general ledger that is used to record assets paid by credit card before receiving the bill.", "Account ID", 1),
            ("Accounting: Credit Card Clearing Liability", "1", "Account in the general ledger that is used to record the liability incurred when ordering by credit card before receiving the bill.", "Account ID", 1),
            ("Accounting: Credit Memo Accounts", "[\"1\"]", "Accounts in the general ledger that represent cogs accounts.", "Account ID List", 1),
            ("Accounting: Default Use Inventory Account", "1", "Account in the general ledger that is used as the default selection when manually issuing an item out of inventory for use by the company instead of for a job.", "Account ID", 1),
            ("Accounting: Default Variance Account", "1", "The default variance account to use when balancing entries", "Account ID", 1),
            ("Accounting: Indirect Labor1", "1", "Account in the general ledger that is used to record indirect labor costs.", "Account ID", 1),
            ("Accounting: Inventory Variance", "[\"1\"]", "Account in the general ledger that is used to record inventory adjustments / variances.", "Account ID List", 1),
            ("Accounting: Loss/Gain on Exchange Rate", "1", "Account in the general ledger that is used for discounts and rebates taken against receivable accounts.", "Account ID", 1),
            ("Accounting: Receivable Discounts", "1", "Account in the general ledger that is used for discounts and rebates taken against receivable accounts.", "Account ID", 1),
            ("Accounting: Retained Earnings", "1", "Account in the general ledger that is used to record retained earnings.", "Account ID", 1),
            ("Accounting: Service WIP Labor", "1", "Account in the general ledger that is used to record labor costs for service issues", "Account ID", 1),
            ("Accounting: Service WIP Labor - Credit", "1", "Account in the general ledger that is used to record labor costs for service issues", "Account ID", 1),
            ("Accounting: Service WIP Material", "1", "Account in the general ledger that is used to record material costs for service issues", "Account ID", 1),
            ("Accounting: Service WIP Overhead", "1", "Account in the general ledger that is used to record overhead costs for service issues", "Account ID", 1),
            ("Accounting: Service WIP Overhead - Credit", "1", "Account in the general ledger that is used to record overhead costs for service issues", "Account ID", 1),
            ("Accounting: Use Inventory Accounts", "[\"1\"]", "List of accounts that appear as choices when manually issuing an item out of inventory for use by the company instead of for a job.", "Account ID List", 1),
            ("Accounting: WIP Labor", "1", "Account in the general ledger that is used to record \"Work In Process\" labor costs.", "Account ID", 1),
            ("Accounting: WIP Labor - Credit", "1", "Account in the general ledger that is used to record \"Work In Process\" labor costs.", "Account ID", 1),
            ("Accounting: WIP Material", "1", "Account in the general ledger that is used to record \"Work In Process\" material costs.", "Account ID", 1),
            ("Accounting: WIP Overhead", "1", "Account in the general ledger that is used to record \"Work In Process\" overhead costs.", "Account ID", 1),
            ("Accounting: WIP Overhead - Credit", "1", "Account in the general ledger that is used to record \"Work In Process\" overhead costs.", "Account ID", 1),
            ("Allow Automatic Quote Expiration", "false", "Indicates if open expired quotes can be closed.", "Boolean", 0),
            ("Auto Issue To Manufacturing Parts", "false", "Automatically issue materials that are in stock when releasing work", "Boolean", 0),
            ("Auto Request Outside Operation PO", "false", "Auto request Outside operation purchase order", "Boolean", 0),
            ("Auto Send To Production", "false", "Auto Send To Production", "Boolean", 0),
            ("Balance Sheet Start Date", "08/01/2016", "The date from which the records needs to be pulled to show up on a balance sheet", "Date", 1),
            ("Buyer Users", "[\"1\"]", "Users who are buyers", "User ID List", 0),
            ("Check Print Account Number", "1853762365", "Account number used for the  check printing service.", "String", 1),
            ("Check Print Courier Code", "USPS", "Courier code used for the check printing service.", "String", 1),
            ("Check Print Customer ID", "TARUSCOM", "Customer ID used for the check printing service.", "String", 1),
            ("Check Print Form Code", "AP6", "Form Code used for the check printing service.", "String", 1),
            ("Checking Accounts", "[\"1\"]", "Checking accounts ", "Account ID List", 1),
            ("Combine Routers Only Within Jobs", "true", "When releasing work orders, if true, the system will only combine like routers on work orders if they are from the same job..", "Boolean", 0),
            ("Company Address1: Service", "", "The first address line for the service department.ok", "String", 0),
            ("Company Address1: Standard", "", "The first address line for the company.", "String", 0),
            ("Company Address2: Service", "", "The second address line for the service department..", "String", 0),
            ("Company Address2: Standard", "", "The second address line for the company.", "String", 0),
            ("Company Address3: Service", "", "The third address line for the service department.", "String", 0),
            ("Company Address3: Standard", "", "The third address line for the company.", "String", 0),
            ("Company Attention: Service", "", "The attention line for the service department address.", "String", 0),
            ("Company Attention: Standard", "", "The attention line for the company address.", "String", 0),
            ("Company Billing Email: Service", "", "The email address for the service department.", "String", 0),
            ("Company Billing Email: Standard", "", "The general email address for the company.", "String", 0),
            ("Company City: Service", "", "The city for the service department address.", "String", 0),
            ("Company City: Standard", "", "The city for the company address.", "String", 0),
            ("Company Country: Service", "", "The country for the service department address.", "String", 0),
            ("Company Country: Standard", "", "The country for the company address.", "String", 0),
            ("Company Email: Purchasing", "", "The general email address for the purchasing department.", "String", 0),
            ("Company Email: Service", "", "The email address for the service department.", "String", 0),
            ("Company Email: Standard", "", "The general email address for the company.", "String", 0),
            ("Company Fax: Sales", "", "The fax number for the sales department.", "String", 0),
            ("Company Fax: Service", "", "The fax number for the service department.", "String", 0),
            ("Company Fax: Standard", "", "The main fax number for the company.", "String", 0),
            ("Company Latitude", "", "The latitude coordinate value of company address", "String", 0),
            ("Company Longitude", "", "The longitude coordinate value of company address", "String", 0),
            ("Company Name: Service", "", "The company name for the service department / devision.", "String", 0),
            ("Company Name: Standard", "", "The company name.", "String", 0),
            ("Company Name: Standard Short", "", "Short name used by the company.", "String", 0),
            ("Company Phone: Service", "", "The phone number for the service department.", "String", 0),
            ("Company Phone: Standard", "", "The main phone number for the company.", "String", 0),
            ("Company Purchasing Email Backup", "", "The general email address for the company to store purchasing emails", "String", 0),
            ("Company State: Service", "", "The state for the service department address.", "String", 0),
            ("Company State: Standard", "", "The state for the company address.", "String", 0),
            ("Company Website: Service", "", "The website of the service department.", "String", 0),
            ("Company Website: Standard", "", "The website of the company.", "String", 0),
            ("Company Zip: Service", "", "The zip / postal code for the service department address.", "String", 0),
            ("Company Zip: Standard", "", "The zip / postal code for the company address.", "String", 0),
            ("Confirm Purchase Order To", null, "Email address used for", "String", 0),
            ("Customization: Default Colors", "\"#2c3e50\", \"#d7ecfd\", \"#ecf0f1\", \"#ffffff\", \"#000000\"", "The Default Colors for Panel Styles ", "String List", 0),
            ("Default Calendar Name", "My Calendar", "Default value to display the users calendar", "String", 0),
            ("Default Calendar Style", "#7cbae6", "Default style value for the users calendar", "String", 0),
            ("Default Checking Account", "\"1\"", " Default Checking Account", "Account ID", 1),
            ("Default Currency: Standard", "1", "Default Currency", "Currency ID", 0),
            ("Default Password", "Passme12!", "Default Password for user migration", "String", 0),
            ("Email Account", "", "The account to send mail notifications from", "String", 0),
            ("Email Display Name", "", "The display name for notification emails", "String", 0),
            ("Email Host", "", "The mail server to use for notifications", "String", 0),
            ("Email Pass", "", "The password to login to the mail account with", "String", 0),
            ("Email Port", "587", "The port used for sending emails", "Int", 0),
            ("Email SSL", "true", "Use SSL for sending notification emails", "String", 0),
            ("External File Vault Integration", "false", "Allows for viewing item information from external file Vault.", "Boolean", 0),
            ("File Vault Address", "", "The address to retrieve information from external file Vault.", "String", 0),
            ("File Vault API Key", "", "The API Key to retrieve information from external file Vault.", "String", 0),
            ("File Vault App ID", "", "The App ID to retrieve information from external file Vault.", "String", 0),
            ("Force Task Review Frequency", "30", "Frequency in days that tasks must be updated. If a task's last activity is outside of this range, then the user assigned is forced to address it before they can do anything ELSE.", "Int", 0),
            ("Go Live Date", "2025-10-27", "Date from which Go Live checks will be applied   in production", "Date", 1),
            ("Human Resources Head", "1", "User Id of the human resources head", "User ID", 0),
            ("Item Prefix", "", "The characters that are added to the beginning of an item to produce an Item ID. For example item id 1234 becomes item TP1234.", "String", 0),
            ("JPMorgan Date Format", "MMddyyyy", "Date format used for the check printing service.", "String", 1),
            ("JPMorgan Delimiter", "|", "Delimiter used for the check printing service.", "String", 1),
            ("JPMorgan Field Separator", ",", "Field separator used for the check printing service.", "String", 1),
            ("Labor Report Download for Payroll", "true", "Allows to create labor report specific for payroll process", "Boolean", 1),
            ("Lumidigm Fingerprint Security Level", "2", "The security level used by Lumidigm fingerprint scanners on TPI CLOCK.", "Int", 0),
            ("Operation Estimate Threshold", "10", "Used during review of time spent on work order operations as compared\r\nto the original estimated time. Value can range from 0% to 100%", "Int", 1),
            ("Parts Quote Format", "QuoteParts", "The format to use for parts quotes.", "String", 0),
            ("Premise Check Threshold", "2", "Threshold distance in miles to allow for clock in", "String", 0),
            ("Project Focus Label", "Project Focus", "A label that applies to the project focus across Contact refrences", "String", 0),
            ("Raw Material Items Force Variable Type", "true", "Force all raw material types to not keep stock quantities and specify quantities", "Boolean", 0),
            ("Regular working hours", "40", "Total number of regular hours for a week", "Int", 1),
            ("Router: Auto-Apply Changes to All Occurrences", "False", "When enabled, changes made to a router are automatically applied to all matching occurrences and any related open work orders.", "Boolean", 0),
            ("Sales Quote Format", "QuoteSales", "The format to use for sales quotes.", "String", 0),
            ("Sales Representative Users", "[\"1\"]", "Users who are sales representatives", "User ID List", 0),
            ("Server URL", "", "The URL of the server. Used for generating notification emails.", "String", 0),
            ("Service Enabled", "true", "Indicates if service specific functionality is enabled.", "Boolean", 0),
            ("Service Production Request: Default Assignee", "1", "Default Service Production request Assignee", "User ID", 0),
            ("Service Production Request: Default Members", "[\"1\"]", "Default Service Production request Members", "User ID List", 0),
            ("Shipper Format", "shipper", "The format to use for Shipper.", "String", 1),
            ("Skip Closed Operation Check", "true", "Allows to skip closing operation while Issuing/Closing Work orders.", "Boolean", 0),
            ("Skip Issue Material", "true", "Do A Material Issued Check Before Allowing Clock In", "Boolean", 0),
            ("Skip Location Checks", "true", "Indicates if latitude & longitude location checks are skipped while clocking in.", "Boolean", 0),
            ("Tax ID", "", "The tax id number", "String", 0),
            ("User Interface: Full Letterhead ID", "58435", "The attachment id of the file used for the full letterhead in reports throughout the software.", "Int", 0),
            ("User Interface: Report Footer ID", "58435", "The sales quote report footer image.", "Int", 0),
            ("User Interface: Report Logo ID", "58435", "The attachment id of the logo used on reports throughout the software.", "Int", 0),
            ("Year End Rollover Request: Default Assignee", "1", "The default assignee of the task that is created when a year end rollover request is added.", "User ID", 1),
            };

            const string upsertSettingSql = @"
            INSERT INTO `settings` (`Key`,`Value`,`Description`,`Type`,`AccountSetting`)
            VALUES (@k,@v,@d,@t,@a)
            ON DUPLICATE KEY UPDATE
                `Value`=VALUES(`Value`),
                `Description`=VALUES(`Description`),
                `Type`=VALUES(`Type`),
                `AccountSetting`=VALUES(`AccountSetting`);";

            foreach (var s in settings)
            {
                await Exec(tenantConn, tx, upsertSettingSql,
                    new MySqlParameter("@k", s.Key ?? (object)DBNull.Value),
                    new MySqlParameter("@v", s.Value ?? (object)DBNull.Value),
                    new MySqlParameter("@d", s.Description ?? (object)DBNull.Value),
                    new MySqlParameter("@t", s.Type ?? (object)DBNull.Value),
                    new MySqlParameter("@a", s.AccountSetting));
            }


            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
        finally
        {
            await Exec(tenantConn, "SET FOREIGN_KEY_CHECKS=1;");
        }
    }


    // ----------------- Compensation -----------------
    private static async Task CompensateAsync(AppConfig cfg, long customerId, long licTenantID, List<licenses> licenses,
        string? multiTenantId, string? aspnetuserId, string dbName, ILogger logger)
    {
        try
        {
            await using var lic = new MySqlConnection(cfg.ConnectionStrings.Licensing);
            await lic.OpenAsync();

            if (licenses.Any())
            {
                foreach (var license in licenses)
                {
                    await Exec(lic, "DELETE FROM customerlicenses WHERE LicenseID=@id;", P("@id", license.customerLicenseId));
                    await Exec(lic, "DELETE FROM licensetypes WHERE LicenseTypeID=@id;", P("@id", license.licenseTypeId));
                }
            }
            if (licTenantID > 0)
                await Exec(lic, "DELETE FROM tenants WHERE TenantID=@id;", P("@id", licTenantID));
            if (customerId > 0)
                await Exec(lic, "DELETE FROM customers WHERE CustomerID=@id;", P("@id", customerId));
        }
        catch (Exception ex) { logger.LogError(ex, "Compensation (Licensing) failed"); }

        try
        {
            await using var multi = new MySqlConnection(cfg.ConnectionStrings.Multitenant);
            await multi.OpenAsync();

            if (!string.IsNullOrEmpty(multiTenantId))
                await Exec(multi, "DELETE FROM usertenants WHERE TenantId=@tid AND UserId= @appUserId", P("@tid", multiTenantId), P("@appUserId", aspnetuserId));
            if (!string.IsNullOrEmpty(multiTenantId))
                await Exec(multi, "DELETE FROM tenants WHERE Id=@tid;", P("@tid", multiTenantId));
            if (!string.IsNullOrEmpty(aspnetuserId))
                await Exec(multi, "DELETE FROM aspnetusers WHERE Id=@uid;", P("@uid", aspnetuserId));
        }
        catch (Exception ex) { logger.LogError(ex, "Compensation (Multitenant) failed"); }

        try
        {
            await using var admin = new MySqlConnection(cfg.ConnectionStrings.SourceTenant);
            await admin.OpenAsync();
            await Exec(admin, $"DROP DATABASE IF EXISTS `{dbName}`;");
        }
        catch (Exception ex) { logger.LogError(ex, "Compensation (Drop DB) failed"); }
    }

    // ----------------- Helpers -----------------
    private static string SafeDbName(string raw)
    {
        // keep simple: lower, replace non [a-z0-9_] with _
        var s = raw.Trim().ToLowerInvariant();
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (!((chars[i] >= 'a' && chars[i] <= 'z') || (chars[i] >= '0' && chars[i] <= '9') || chars[i] == '_'))
                chars[i] = '_';
        var cleaned = new string(chars);
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "tenant";
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    private static async Task Exec(MySqlConnection c, string sql, params MySqlParameter[] ps)
    {
        await Retry.Run(async () =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 120;
            if (ps is { Length: > 0 }) cmd.Parameters.AddRange(ps);
            await cmd.ExecuteNonQueryAsync();
        });
    }

    private static async Task Exec(MySqlConnection c, MySqlTransaction tx, string sql, params MySqlParameter[] ps)
    {
        await Retry.Run(async () =>
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.CommandTimeout = 120;
            if (ps is { Length: > 0 }) cmd.Parameters.AddRange(ps);
            await cmd.ExecuteNonQueryAsync();
        });
    }

    // NULL-safe, works for Nullable<T>, returns default when no rows/NULL
    private static async Task<T?> Scalar<T>(MySqlConnection c, string sql, params MySqlParameter[] ps)
    {
        return await Retry.Run(async () =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 120;
            if (ps is { Length: > 0 }) cmd.Parameters.AddRange(ps);
            var o = await cmd.ExecuteScalarAsync();
            if (o is null || o is DBNull) return default;
            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(o, target, CultureInfo.InvariantCulture);
        });
    }
    private static async Task EnsureDbNameIsAvailableAsync(MySqlConnection adminConn, string targetDbName, string? protectedDb = null)
    {
        if (string.IsNullOrWhiteSpace(targetDbName))
            throw new ArgumentException("Target database name is required.", nameof(targetDbName));

        // Guard: don’t allow matching the source template DB either
        if (!string.IsNullOrWhiteSpace(protectedDb) &&
            string.Equals(targetDbName, protectedDb, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Target database name '{targetDbName}' matches the source/template database. Choose a different TenantKey.");

        var exists = await Scalar<long?>(adminConn,
            "SELECT COUNT(*) FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME=@n;", P("@n", targetDbName)) ?? 0;

        if (exists > 0)
            throw new InvalidOperationException($"Target database '{targetDbName}' already exists. Choose a different TenantKey.");
    }

    private static async Task<T?> Scalar<T>(MySqlConnection c, MySqlTransaction tx, string sql, params MySqlParameter[] ps)
    {
        return await Retry.Run(async () =>
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.CommandTimeout = 120;
            if (ps is { Length: > 0 }) cmd.Parameters.AddRange(ps);
            var o = await cmd.ExecuteScalarAsync();
            if (o is null || o is DBNull) return default;
            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(o, target, CultureInfo.InvariantCulture);
        });
    }

    private static MySqlParameter P(string name, object? value) => new(name, value ?? DBNull.Value);

    public static async Task<MySqlConnection> OpenTenantAsync(string sourceConnString, string dbName)
    {
        var csb = new MySqlConnectionStringBuilder(sourceConnString) { Database = dbName };
        var conn = new MySqlConnection(csb.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }
}


public class licenses
{
    public long licenseTypeId { get; set; }
    public long customerLicenseId { get; set; }
    public string UniqueToken { get; set; }
}
