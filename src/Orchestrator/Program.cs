using DeCloud.Orchestrator.Services.CloudInit;
using DeCloud.Orchestrator.Services.CloudInit.Resolvers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Driver;
using Orchestrator.Background;
using Orchestrator.Extensions;
using Orchestrator.Hubs;
using Orchestrator.Infrastructure;
using Orchestrator.Interfaces;
using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Middleware;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services;
using Orchestrator.Services.SystemVm;
using Orchestrator.Services.Tenant;
using Orchestrator.Services.VmScheduling;
using Serilog;
using Serilog.Events;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;

// Configure Serilog
Log.Logger = new LoggerConfiguration()
    // These two write every address in full, coming in and going out. Some carry secrets:
    // a VM password and login token (terminal, files, live updates), or whatever a
    // customer's own site puts there. RequestLoggingMiddleware logs requests without them.
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    .WriteTo.Console()
    .WriteTo.File("logs/orchestrator-.log", rollingInterval: RollingInterval.Day)
    .CreateLogger();

var builder = WebApplication.CreateBuilder(args);

// Use Serilog
builder.Host.UseSerilog();

// =====================================================
// MongoDB Configuration
// =====================================================
// A stored record may have fields this version doesn't know: ones an earlier release wrote, or a
// newer one, when the server goes back to the version before. Without this the first such record
// stops the start. Must come before anything reads or writes a record.
ConventionRegistry.Register("fields of other releases",
    new ConventionPack { new IgnoreExtraElementsConvention(true) }, _ => true);

var mongoConnectionString = builder.Configuration.GetConnectionString("MongoDB");
IMongoDatabase? mongoDatabase = null;

if (!string.IsNullOrEmpty(mongoConnectionString))
{
    try
    {
        builder.Services.AddSingleton<IMongoClient>(sp =>
        {
            var settings = MongoClientSettings.FromConnectionString(mongoConnectionString);
            settings.ServerApi = new ServerApi(ServerApiVersion.V1);
            settings.ConnectTimeout = TimeSpan.FromSeconds(60);
            // SocketTimeout bounds each socket read, including cursor getMore batches
            // during the startup state-load (which pulls whole collections). At 10s it
            // was too tight for this link to Atlas: fetching even ~2500 tiny usageRecords
            // took ~11.75s wall despite a 2ms server-side query, so the load timed out —
            // and a failed load is fatal in Production, crash-looping the service. 60s
            // stops a correct operation from being killed prematurely.
            // NOTE: the underlying slowness (small fetches taking >10s over the wire) is
            // a network/cluster problem to fix separately — this only removes the too-tight
            // ceiling; it does not make the link fast.
            settings.SocketTimeout = TimeSpan.FromSeconds(60);

            return new MongoClient(settings);
        });

        builder.Services.AddSingleton(sp =>
        {
            var client = sp.GetRequiredService<IMongoClient>();
            var databaseName = MongoUrl.Create(mongoConnectionString).DatabaseName ?? "decloud";
            return client.GetDatabase(databaseName);
        });

        // Test connection during startup
        var tempClient = new MongoClient(mongoConnectionString);
        var databaseName = MongoUrl.Create(mongoConnectionString).DatabaseName ?? "decloud";
        mongoDatabase = tempClient.GetDatabase(databaseName);

        // Ping to verify connection
        mongoDatabase.RunCommand<MongoDB.Bson.BsonDocument>(new MongoDB.Bson.BsonDocument("ping", 1));

        Log.Information("✓ MongoDB connected successfully: {Database}", databaseName);

        // For 'decloud secrets replace database', before it changes anything.
        if (args.Contains("--check-database"))
        {
            var check = mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("connectionChecks");
            check.InsertOne(new MongoDB.Bson.BsonDocument("at", DateTime.UtcNow));
            check.DeleteMany(Builders<MongoDB.Bson.BsonDocument>.Filter.Empty);
            Console.WriteLine($"nodes: {mongoDatabase.GetCollection<MongoDB.Bson.BsonDocument>("nodes").CountDocuments(Builders<MongoDB.Bson.BsonDocument>.Filter.Empty)}");
            return;
        }
    }
    catch (Exception ex)
    {
        // Not on without it: an Orchestrator that knows no nodes answers each of them that its
        // login is wrong, and their owners would have to register them again. systemd tries again.
        // The driver quotes a malformed address, password and all, so that one isn't passed on.
        var problem = ex is MongoConfigurationException or FormatException
            ? "ConnectionStrings:MongoDB is not a valid address"
            : ex.GetBaseException().Message;
        Log.Fatal("The database can't be used: {Problem}", problem);
        Log.CloseAndFlush();
        Environment.Exit(1);
    }
}
else
{
    Log.Warning("⚠ MongoDB not configured - using in-memory storage (data will not persist!)");
}

builder.Services.Configure<PlatformDefaults>(builder.Configuration.GetSection("PlatformDefaults"));

// =====================================================
// Core Services
// =====================================================
builder.Services.AddSingleton(sp =>
{
    var database = sp.GetService<IMongoDatabase>();
    var logger = sp.GetRequiredService<ILogger<DataStore>>();
    return new DataStore(database, logger);
});
builder.Services.AddSingleton<IJwtRevocationService>(sp =>
{
    var db = sp.GetService<IMongoDatabase>();
    var logger = sp.GetRequiredService<ILogger<JwtRevocationService>>();
    return new JwtRevocationService(db, logger);
});
builder.Services.AddSingleton<INonceStore>(sp =>
    new NonceStore(
        sp.GetService<IMongoDatabase>(),
        sp.GetRequiredService<ILogger<NonceStore>>()));
builder.Services.AddSingleton<IRefreshTokenStore>(sp =>
    new RefreshTokenStore(
        sp.GetService<IMongoDatabase>(),
        sp.GetRequiredService<ILogger<RefreshTokenStore>>()));

// Terms of Service — loads the embedded document + computes its hash at startup;
// records wallet-signed acceptances in "tos_acceptances". Singleton (like
// JwtRevocationService) and factory-registered so the nullable IMongoDatabase is
// passed through. Safe to inject into the singleton VmService.
builder.Services.AddSingleton<ITosService>(sp =>
{
    var db = sp.GetService<IMongoDatabase>();
    var config = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<TosService>>();
    return new TosService(db, config, logger);
});

// Enforcement core. The blocklist (gate predicate + denylist/audit storage) is a
// singleton — injected into the singleton VmService. The enforcement facade (suspend
// + stop VMs) is scoped and used only by AdminComplianceController.
builder.Services.AddSingleton<IWalletBlocklistService>(sp =>
{
    var db = sp.GetService<IMongoDatabase>();
    var dataStore = sp.GetRequiredService<DataStore>();
    var logger = sp.GetRequiredService<ILogger<WalletBlocklistService>>();
    return new WalletBlocklistService(db, dataStore, logger);
});
builder.Services.AddScoped<IEnforcementService, EnforcementService>();

// Abuse-report intake (Phase 4). Self-contained store (owns "abuse_reports" + the per-year
// sequence), factory-registered so the nullable IMongoDatabase passes through. Intake only —
// enforcement stays with IEnforcementService.
builder.Services.AddSingleton<IAbuseReportService>(sp =>
{
    var db = sp.GetService<IMongoDatabase>();
    var logger = sp.GetRequiredService<ILogger<AbuseReportService>>();
    return new AbuseReportService(db, sp.GetRequiredService<NoticeService>(), logger);
});

// Compression for the front-end's JavaScript and CSS (see UseResponseCompression below).
// Only these types: they are public and the same for everyone. Compressing private answers
// over HTTPS can leak secrets (the BREACH attack), so JSON and HTML must stay out of the list.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = ["text/javascript", "text/css"];
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);

builder.Services.AddSingleton<ISchedulingConfigService, SchedulingConfigService>();
builder.Services.AddScoped<NodePerformanceEvaluator>();
builder.Services.AddSingleton<NodeCapacityCalculator>();
builder.Services.AddSingleton<IVmSchedulingService, VmSchedulingService>();
builder.Services.AddHttpClient("RelayApi");
builder.Services.AddSingleton<IRelayNodeService, RelayNodeService>();
builder.Services.AddSingleton<IDhtNodeService, DhtNodeService>();
builder.Services.AddSingleton<IBlockStoreService, BlockStoreService>();
builder.Services.AddSingleton<CopyConfirmations>();
builder.Services.AddSingleton<VmRebuilder>();
builder.Services.AddOptions<MoveOptions>().BindConfiguration("Move");
builder.Services.AddSingleton<PlatformNodes>();
builder.Services.AddSingleton<CreditLimit>();
builder.Services.AddSingleton<SnapshotNodes>();
builder.Services.AddSingleton<SnapshotCopies>();
builder.Services.AddSingleton<SnapshotService>();
builder.Services.AddSingleton<VmMover>();
builder.Services.AddOptions<UpgradeOptions>().BindConfiguration("Upgrade");
builder.Services.AddSingleton<VmUpgradeService>();
builder.Services.AddSingleton<SolutionService>();
builder.Services.AddSingleton<VmPartners>();
builder.Services.AddSingleton<VmLineService>();
builder.Services.AddSingleton<IWireGuardManager, WireGuardManager>();
builder.Services.AddSingleton<HttpClient>();
builder.Services.AddSingleton<INodeService, NodeService>();
builder.Services.AddSingleton<NodeAgentKeys>();
builder.Services.AddSingleton<NodeAgentTls>();
builder.Services.AddSingleton<VmExportLinks>();
builder.Services.AddSingleton<CopyKeyService>();
builder.Services.AddSingleton<IVmNameService, VmNameService>();
builder.Services.AddSingleton<IVmService, VmService>();
builder.Services.AddHostedService<TenantVmReconciler>();
builder.Services.AddSingleton<IVmLifecycleManager, VmLifecycleManager>();
// Command delivery service (hybrid push-pull)
builder.Services.AddSingleton<INodeCommandService, NodeCommandService>();
builder.Services.AddSingleton<IVmNotificationService, VmNotificationService>();
builder.Services.AddSingleton(sp => new NoticeService(
    sp.GetService<IMongoDatabase>(),
    sp.GetRequiredService<DataStore>(),
    sp.GetServices<INoticeChannel>(),
    sp.GetRequiredService<IHubContext<OrchestratorHub>>(),
    sp.GetRequiredService<ILogger<NoticeService>>()));
builder.Services.AddSingleton<OutageNotices>();
builder.Services.AddSingleton<EarnedCredits>();
builder.Services.AddSingleton(sp => new ConnectedAccounts(
    sp.GetService<IMongoDatabase>(),
    sp.GetRequiredService<CreditLedger>(),
    sp.GetRequiredService<EarnedCredits>(),
    sp.GetRequiredService<IWalletBlocklistService>(),
    sp.GetRequiredService<NoticeService>(),
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<ConnectedAccounts>>()));
builder.Services.AddSingleton(sp => new Rewards(
    sp.GetService<IMongoDatabase>(),
    sp.GetRequiredService<CreditLedger>(),
    sp.GetRequiredService<EarnedCredits>(),
    sp.GetRequiredService<ConnectedAccounts>(),
    sp.GetRequiredService<IWalletBlocklistService>(),
    sp.GetRequiredService<NoticeService>(),
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<Rewards>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<Rewards>());
if (builder.Configuration.GetValue<bool>("Notices:LogChannel"))
    builder.Services.AddSingleton<INoticeChannel, LogNoticeChannel>();
builder.Services.AddHostedService(sp => new NoticeSender(
    sp.GetService<IMongoDatabase>(),
    sp.GetServices<INoticeChannel>(),
    sp.GetRequiredService<ILogger<NoticeSender>>()));

// UserService needs IWebHostEnvironment for dev mode signature validation
builder.Services.AddSingleton<IUserService, UserService>();
builder.Services.AddSingleton<IEventService, EventService>();
builder.Services.AddHttpClient<ITerminalService, TerminalService>();

// Node Marketplace Service (for node discovery and search)
builder.Services.AddSingleton<INodeMarketplaceService, NodeMarketplaceService>();

// Node Reputation Service (for uptime tracking and VM metrics)
builder.Services.AddSingleton<INodeReputationService, NodeReputationService>();

// Template Service (for marketplace VM templates)
builder.Services.AddSingleton<ITemplateService, TemplateService>();
builder.Services.AddSingleton<TemplateSeederService>();
builder.Services.AddSingleton<SystemVmTemplateSeeder>();
builder.Services.AddSingleton<BinaryReleaseResolver>();
// Seeds relay/dht/blockstore templates in the background, retrying until GitHub answers.
builder.Services.AddHostedService<SystemVmTemplateSeedingService>();
builder.Services.AddHttpClient("github-releases");


// Tenant VM template seeder — composes base-tenant.yaml + tenant-vms/general/
// cloud-init.yaml from DeCloud.Builds, declares Variables, upserts platform-general.
builder.Services.AddSingleton<TenantVmTemplateSeeder>();
builder.Services.AddHttpClient<TenantVmTemplateSeeder>()
    .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(30));

// Cloud-init rendering pipeline
builder.Services.AddVariableResolverRegistry();
builder.Services.AddPlatformCommonResolvers();
builder.Services.AddSystemVmResolvers();
builder.Services.AddCloudInitRenderer();
builder.Services.AddCloudInitValidator();
// Shared base-tenant source for the authored compose path (Phase 0). Minimal
// fetch + process-memo; no consumer until Phase 2.
builder.Services.AddSingleton<IBaseTenantSource, BaseTenantSource>();

// Locality (country/region/zone reference data + validation)
builder.Services.AddLocalityServices();

// Constraint evaluator (scheduling-constraint vocabulary + evaluation).
// Phase A: registered but not yet called from ApplyHardFiltersAsync.
// See docs/SCHEDULING.md §7. Wire-up lands in Phase B.
builder.Services.AddSingleton<IConstraintEvaluator, ConstraintEvaluator>();

// Review Service (universal marketplace reviews for templates, nodes, etc.)
builder.Services.AddSingleton<IReviewService, ReviewService>();

// Central Ingress Gateway (optional - for *.vms.decloud.io routing)
builder.Services.Configure<CentralIngressOptions>(builder.Configuration.GetSection("CentralIngress"));
builder.Services.Configure<PricingConfig>(builder.Configuration.GetSection("Pricing"));
builder.Services.AddHttpClient<ICentralCaddyManager, CentralCaddyManager>();
builder.Services.AddSingleton<ICentralIngressService, CentralIngressService>();

// Smart Port Allocation Services
builder.Services.AddSingleton<DirectAccessDnsService>();
builder.Services.AddSingleton<DirectAccessService>();
builder.Services.AddSingleton<IBlockchainService, BlockchainService>();
builder.Services.AddPaymentServices(builder.Configuration);

// Configure JSON serialization for all HttpClient JSON extension methods
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddSingleton<IObligationEligibility, ObligationEligibility>();
builder.Services.AddSingleton<NetworkSpeedTest>();
builder.Services.AddSingleton<ProcessorTest>();
builder.Services.AddSingleton<VmChecks>();
builder.Services.AddSingleton<VmLogins>();
builder.Services.AddSingleton<ObligationStateGenerator>();

// =====================================================
// System VM Reconciliation (declarative, dependency-aware deployment)
// =====================================================
builder.Services.AddSingleton<SystemVmObligationService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SystemVmObligationService>());

// =====================================================
// Background Services
// =====================================================
builder.Services.AddHostedService<AdminUserInitializer>(); // Must run first!
// Lazysync replication audit — asks the block stores which blocks they hold
builder.Services.AddOptions<LazysyncOptions>()
    .Bind(builder.Configuration.GetSection("Lazysync"))
    .Validate(o => o.AuditInterval > TimeSpan.Zero && o.StartupDelay >= TimeSpan.Zero,
        "Lazysync:AuditInterval must be positive and StartupDelay not negative")
    .ValidateOnStart();
builder.Services.AddHostedService<LazysyncManager>();
builder.Services.AddHttpClient("lazysync-audit")
    .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(35));
builder.Services.AddHostedService<NodeHealthMonitorService>();
builder.Services.AddHostedService<RelayHealthMonitor>();
builder.Services.AddHostedService<VmSchedulerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<VmMover>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<VmUpgradeService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SnapshotService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<VmLineService>());
builder.Services.AddHostedService<CleanupService>();
builder.Services.AddHostedService<StatePruningService>();
builder.Services.AddHostedService<NodeReputationMaintenanceService>();

// Add MongoDB sync service if MongoDB is configured
if (mongoDatabase != null)
{
    builder.Services.AddHostedService<MongoDBSyncService>();
}

// =====================================================
// API & Authentication
// =====================================================
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // Use camelCase for all JSON properties
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.PropertyNameCaseInsensitive = true; // Accept any casing
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

// Rate limits apply only to endpoints with [EnableRateLimiting]: the public, unauthenticated
// abuse-report intake (per address) and the start of a speed test (per node or customer).
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("abuse-intake", ctx =>
    {
        // Per client, not everyone under the proxy's address.
        var key = ctx.ClientAddress()?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
    // These tests take up this server's line or processor, so nobody can do one after the other.
    foreach (var (test, who) in new[] { (NetworkSpeedTest.RateLimit, "node_id"), (ProcessorTest.RateLimit, "node_id"), (VmChecks.RateLimit, System.Security.Claims.ClaimTypes.NameIdentifier) })
        options.AddPolicy(test, ctx =>
            RateLimitPartition.GetFixedWindowLimiter(ctx.User.FindFirst(who)?.Value ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 3,
                    Window = TimeSpan.FromMinutes(10),
                    QueueLimit = 0
                }));
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new()
    {
        Title = "DeCloud Orchestrator API",
        Version = "v1",
        Description = "Decentralized cloud computing orchestrator"
    });

    c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme",
        Name = "Authorization",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

// JWT Authentication
// IMPORTANT: Jwt:Key MUST be set via appsettings.json or environment variable (Jwt__Key).
// To replace it, use 'sudo decloud secrets replace login' on the server.
var jwtKey = builder.Configuration["Jwt:Key"];
if (string.IsNullOrWhiteSpace(jwtKey) || jwtKey.StartsWith("CHANGE_ME"))
{
    Log.Fatal("JWT signing key is not configured! Set Jwt:Key in appsettings.json or via environment variable Jwt__Key.");
    Log.Fatal("Without a valid JWT key, node authentication will fail and all nodes will appear offline.");
    throw new InvalidOperationException(
        "JWT signing key is not configured. Set Jwt:Key in appsettings.json or via environment variable Jwt__Key.");
}
var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));

// While the key is being replaced: the key from before, good for one thing only, the very
// tokens that the nodes have now. So they stay online until each has registered again;
// otherwise all would look dead at once, and their VMs would be moved.
var oldJwtKey = builder.Configuration["Jwt:OldKeyForNodes"];
var oldSigningKey = string.IsNullOrWhiteSpace(oldJwtKey) || oldJwtKey == jwtKey
    ? null
    : new SymmetricSecurityKey(Encoding.UTF8.GetBytes(oldJwtKey));

var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "orchestrator";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "orchestrator-client";

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtIssuer,
        ValidAudience = jwtAudience,
        IssuerSigningKeys = oldSigningKey is null ? [signingKey] : [signingKey, oldSigningKey]
    };

    // Allow SignalR and WebSocket proxy to use token from query string
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = async context =>
        {
            var isNode = context.Principal?.IsInRole("node") == true;
            var withNewKey = ReferenceEquals(context.SecurityToken.SigningKey, signingKey);
            if (!withNewKey && !isNode)
            {
                context.Fail("The token was made with a key that is no longer used");
                return;
            }

            // Check JWT revocation list
            var jti = context.Principal?.FindFirst("jti")?.Value;
            if (!string.IsNullOrEmpty(jti))
            {
                var revocationService = context.HttpContext
                    .RequestServices.GetRequiredService<IJwtRevocationService>();

                if (revocationService.IsRevoked(jti))
                {
                    context.Fail("Token has been revoked");
                    return;
                }
            }

            // A node token is valid only while it is the node's current one.
            // Registration issues a new token and records its id in
            // Node.CurrentJti, so every earlier token for that node (and any
            // token for a node that no longer exists) is refused here. Fails
            // closed: no node_id, no jti, no node record or a different jti.
            if (isNode)
            {
                var nodeId = context.Principal!.FindFirst("node_id")?.Value;
                var node = string.IsNullOrEmpty(nodeId)
                    ? null
                    : await context.HttpContext.RequestServices
                        .GetRequiredService<DataStore>().GetNodeAsync(nodeId);

                if (node is null ||
                    string.IsNullOrEmpty(jti) ||
                    !string.Equals(node.CurrentJti, jti, StringComparison.Ordinal))
                {
                    context.Fail("Node token is not the node's current token");
                    return;
                }

                if (withNewKey) return;

                // The old key may be known to others, who could write anything into a token
                // made with it. So it must be, letter for letter, the token we gave this node.
                var token = (context.SecurityToken as JsonWebToken)?.EncodedToken ?? "";
                if (node.ApiKeyHash != Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token))))
                {
                    context.Fail("The token was made with a key that is no longer used");
                    return;
                }

                // 'decloud secrets' on the server looks for this line.
                Log.Warning("Node {NodeName} still uses the old login key. On the node: sudo decloud register", node.Name);
            }
        },
        OnMessageReceived = context =>
        {
            var path = context.HttpContext.Request.Path;

            // SignalR hub connections use access_token query param
            var accessToken = context.Request.Query["access_token"];
            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hub"))
            {
                context.Token = accessToken;
            }

            return Task.CompletedTask;
        }
    };
})
.AddSocialSignIn(builder.Configuration);

builder.Services.AddAuthorization();

// SignalR
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
});

// =====================================================
// CORS Configuration (Updated for Vite)
// =====================================================
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (builder.Environment.IsDevelopment())
        {
            // Development: Allow Vite dev server
            policy
                .WithOrigins(
                    "http://localhost:3000",      // Vite default port
                    "http://localhost:5173",      // Alternative Vite port
                    "http://127.0.0.1:3000",
                    "http://127.0.0.1:5173"
                )
                .AllowAnyMethod()
                .AllowAnyHeader()
                .AllowCredentials();

            Log.Information("CORS configured for development: Vite dev server (localhost:3000)");
        }
        else
        {
            // Production: Same-origin (no CORS needed), but allow configured origins
            var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>()
                ?? Array.Empty<string>();

            if (allowedOrigins.Length > 0)
            {
                policy
                    .WithOrigins(allowedOrigins)
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials();

                Log.Information("CORS configured for production with origins: {Origins}",
                    string.Join(", ", allowedOrigins));
            }
            else
            {
                // No CORS needed - same origin
                policy
                    .AllowAnyOrigin()
                    .AllowAnyMethod()
                    .AllowAnyHeader();

                Log.Information("CORS configured: Allow any origin (same-origin deployment)");
            }
        }
    });
});

// Health checks
builder.Services.AddHealthChecks()
    .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy())
    .AddCheck("mongodb", () =>
    {
        if (mongoDatabase == null)
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Degraded(
                "MongoDB not configured - using in-memory storage");

        try
        {
            mongoDatabase.RunCommand<MongoDB.Bson.BsonDocument>(
                new MongoDB.Bson.BsonDocument("ping", 1));
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("MongoDB connected");
        }
        catch (Exception ex)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy(
                "MongoDB connection failed", ex);
        }
    });

var app = builder.Build();
app.Services.GetRequiredService<CopyKeyService>(); // a key that can't be read must not go unnoticed until a node asks

// What our own pages may load. Scripts only from this server: no inline script, no eval, so a
// script smuggled into a page does not run. The other hosts are what the wallet window (Reown
// AppKit: WalletConnect, Coinbase) needs; check them when updating it:
// https://docs.reown.com/advanced/security/content-security-policy
var contentSecurityPolicy = string.Join("; ",
    "default-src 'self'",
    "script-src 'self'",
    "style-src 'self' 'unsafe-inline'", // React and the wallet window style elements directly
    "img-src 'self' https: data: blob:", // template authors link icons from their own servers
    "font-src 'self' data: https://fonts.reown.com",
    "connect-src 'self'"
        + " https://*.walletconnect.org wss://*.walletconnect.org"
        + " https://*.walletconnect.com wss://*.walletconnect.com"
        + " https://api.web3modal.org"
        + " https://www.walletlink.org wss://www.walletlink.org https://rpc.wallet.coinbase.com",
    "frame-src https://*.walletconnect.org https://*.walletconnect.com",
    "object-src 'none'",
    "base-uri 'none'",
    "form-action 'self'",
    "frame-ancestors 'none'"); // no other website may show DeCloud inside its own page

// First in line, so that it covers every answer. Customers' own sites never come through here:
// Caddy sends their visitors straight to the node.
app.Use((context, next) =>
{
    {
        var headers = context.Response.Headers;

        // Caddy tells which way the visitor came. Its own redirect to HTTPS never runs, because
        // our route listens on port 80 too. Direct calls on this machine carry no such header.
        var scheme = context.Request.Headers["X-Forwarded-Proto"].ToString();
        if (scheme == "http")
        {
            var request = context.Request;
            headers.Location = Microsoft.AspNetCore.Http.Extensions.UriHelper.BuildAbsolute(
                "https", new HostString(request.Host.Host), request.PathBase, request.Path, request.QueryString);
            context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
            return Task.CompletedTask;
        }
        if (scheme == "https")
        {
            headers.StrictTransportSecurity = "max-age=2592000"; // 30 days; this host only
            context.Request.Scheme = scheme; // for cookies (Secure) and the address Google and GitHub send visitors back to
        }

        // Development has no pages of its own here, only Swagger, which needs inline scripts.
        if (!app.Environment.IsDevelopment())
            headers.ContentSecurityPolicy = contentSecurityPolicy;
        headers.XFrameOptions = "DENY"; // the same, for old browsers
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    }
    return next(context);
});

// =====================================================
// CRITICAL: Load State from MongoDB on Startup
// =====================================================
if (mongoDatabase != null)
{
    using (var scope = app.Services.CreateScope())
    {
        var dataStore = scope.ServiceProvider.GetRequiredService<DataStore>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

        logger.LogInformation("⏳ Loading state from MongoDB...");

        try
        {
            await dataStore.LoadStateFromDatabaseAsync();
            logger.LogInformation("✓ State loaded successfully from MongoDB");

            // Load revoked JWTs into memory cache
            var revocationService = app.Services.GetRequiredService<IJwtRevocationService>();
            await revocationService.LoadFromStoreAsync();

            var ingressService = scope.ServiceProvider.GetRequiredService<ICentralIngressService>();
            if (ingressService.IsEnabled)
            {
                // Configure orchestrator route FIRST — stores the upstream
                // so it's included in the first ReloadAllRoutesAsync call.
                try
                {
                    var orchestratorDomain = builder.Configuration
                        .GetValue<string>("CentralIngress:OrchestratorDomain");

                    if (!string.IsNullOrEmpty(orchestratorDomain))
                    {
                        var caddyManager = scope.ServiceProvider
                            .GetRequiredService<ICentralCaddyManager>();

                        caddyManager.EnsureOrchestratorRoute(
                            orchestratorDomain,
                            $"localhost:{builder.Configuration.GetValue<int>("ApiPort", 5050)}");

                        logger.LogInformation(
                            "✓ Orchestrator route configured: https://{Domain} → localhost:5050",
                            orchestratorDomain);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Failed to configure orchestrator domain route");
                }

                logger.LogInformation("🔄 Restoring CentralIngress routes for Running VMs...");
                await ingressService.RestoreRunningVmRoutesAsync();
                logger.LogInformation("✓ CentralIngress route restore complete");

                // ==================== Restore WireGuard Peers for Relay Nodes ====================
                logger.LogInformation("🔄 Restoring WireGuard peers for relay nodes...");

                var wgManager = scope.ServiceProvider.GetRequiredService<IWireGuardManager>();
                var relayNodes = (await dataStore.GetAllNodesAsync())
                    .Where(n => n.RelayInfo != null &&
                                !string.IsNullOrEmpty(n.RelayInfo.WireGuardPublicKey) &&
                                n.RelayInfo.RelaySubnet > 0)
                    .ToList();

                logger.LogInformation("Found {Count} active relay nodes to restore", relayNodes.Count);

                foreach (var relay in relayNodes)
                {
                    try
                    {
                        var hasPeer = await wgManager.HasRelayPeerAsync(relay);
                        if (!hasPeer)
                        {
                            logger.LogInformation("Restoring WireGuard peer for relay {RelayId} ({Name})",
                                relay.Id, relay.Name);

                            var added = await wgManager.AddRelayPeerAsync(relay);
                            if (added)
                            {
                                logger.LogInformation("✓ Restored relay {RelayId} as WireGuard peer", relay.Id);
                            }
                            else
                            {
                                logger.LogWarning("Failed to restore relay {RelayId} as WireGuard peer", relay.Id);
                            }
                        }
                        else
                        {
                            logger.LogDebug("Relay {RelayId} already configured as WireGuard peer", relay.Id);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to restore WireGuard peer for relay {RelayId}", relay.Id);
                    }
                }

                logger.LogInformation("✓ WireGuard peer restoration complete");
            }
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "❌ CRITICAL: Failed to load state from MongoDB");

            // In production, this should probably fail-fast
            var isProduction = builder.Environment.IsProduction();
            if (isProduction)
            {
                logger.LogCritical("Production environment detected - cannot start without persistent state");
                throw;  // Crash the application
            }
            else
            {
                logger.LogWarning("Development environment - continuing with empty state");
            }
        }
    }
}

// ==================== Seed Default Configuration ====================
using (var scope = app.Services.CreateScope())
{
    var configService = scope.ServiceProvider.GetRequiredService<ISchedulingConfigService>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
    {
        // This will create default config if it doesn't exist
        var config = await configService.GetConfigAsync();
        logger.LogInformation(
            "Scheduling configuration loaded: v{Version}, Baseline: {Baseline}",
            config.Version, config.BaselineBenchmark);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to load scheduling configuration on startup");
        // Don't fail startup, service will retry on first request
    }
}

// ==================== Auto-Seed Marketplace Templates ====================
using (var scope = app.Services.CreateScope())
{
    var seederService = scope.ServiceProvider.GetRequiredService<TemplateSeederService>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
    {
        // First a copy of what is published, for templates from before versions were kept:
        // seeding may replace them.
        await app.Services.GetRequiredService<DataStore>().KeepPublishedTemplatesAsync();

        logger.LogInformation("⏳ Auto-seeding marketplace templates...");

        // force=false means only create new or update if version is newer
        await seederService.SeedAsync(force: false);

        logger.LogInformation("✓ Marketplace templates seeded successfully");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to seed marketplace templates on startup");
        // Don't fail startup. Tenant templates are retried on the next start;
        // system VM templates are seeded by SystemVmTemplateSeedingService.
    }
}

// =====================================================
// Middleware Pipeline
// =====================================================

// =====================================================
// Static Files Configuration (Vite Integration)
// =====================================================
if (app.Environment.IsDevelopment())
{
    // ===================================
    // DEVELOPMENT MODE
    // ===================================
    // In development, Vite dev server (port 3000) handles frontend
    // .NET only serves API endpoints
    // No static file serving needed

    Log.Information("╔══════════════════════════════════════════════════════════╗");
    Log.Information("║  🔧 DEVELOPMENT MODE                                     ║");
    Log.Information("╚══════════════════════════════════════════════════════════╝");
    Log.Information("");
    Log.Information("  Frontend:      http://localhost:3000 (Vite dev server)");
    Log.Information("  Backend API:   {Url}", app.Urls.FirstOrDefault() ?? "http://localhost:5050");
    Log.Information("  Swagger UI:    {Url}/swagger", app.Urls.FirstOrDefault() ?? "http://localhost:5050");
    Log.Information("");
    Log.Information("  📝 To start frontend:");
    Log.Information("     cd wwwroot");
    Log.Information("     npm run dev");
    Log.Information("");
}
else
{
    // ===================================
    // PRODUCTION MODE
    // ===================================
    // Serve Vite production build from wwwroot/dist/

    var distPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "dist");
    // The app: Vite build of wwwroot-next in wwwroot/dist-app, base '/app/'.
    // dist/ holds the public pages (landing, sign, report, terms).
    var distAppPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "dist-app");

    Log.Information("╔══════════════════════════════════════════════════════════╗");
    Log.Information("║  🚀 PRODUCTION MODE                                      ║");
    Log.Information("╚══════════════════════════════════════════════════════════╝");
    Log.Information("");

    // Must come before the static files it compresses.
    app.UseWhen(
        ctx => ctx.Request.Path.StartsWithSegments("/app/assets") || ctx.Request.Path.StartsWithSegments("/assets"),
        assets => assets.UseResponseCompression());

    // Check if dist/ exists
    if (Directory.Exists(distPath))
    {
        Log.Information("  ✓ Frontend build found: wwwroot/dist/");

        // Serve index.html by default
        app.UseDefaultFiles(new DefaultFilesOptions
        {
            DefaultFileNames = new List<string> { "index.html" },
            FileProvider = new PhysicalFileProvider(distPath),
            RequestPath = ""
        });

        // Serve static files from dist/
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(distPath),
            RequestPath = "",
            OnPrepareResponse = ctx =>
            {
                // Cache static assets with hashes for 1 year
                var file = ctx.File.Name;
                if (file.Contains("-") && (file.EndsWith(".js") || file.EndsWith(".css")))
                {
                    // Hashed files (e.g., index-abc123.js) - cache forever
                    ctx.Context.Response.Headers.Append(
                        "Cache-Control",
                        "public,max-age=31536000,immutable"
                    );
                }
                else if (file.EndsWith(".woff") || file.EndsWith(".woff2"))
                {
                    // Fonts - cache for 1 year
                    ctx.Context.Response.Headers.Append(
                        "Cache-Control",
                        "public,max-age=31536000,immutable"
                    );
                }
                else
                {
                    // Other files (index.html, etc.) - no cache
                    ctx.Context.Response.Headers.Append(
                        "Cache-Control",
                        "no-cache,no-store,must-revalidate"
                    );
                }
            }
        });

        Log.Information("  ✓ Static files configured: Serving from wwwroot/dist/");
    }
    else
    {
        Log.Warning("  ⚠ Frontend build NOT found!");
        Log.Warning("     Expected: {DistPath}", distPath);
        Log.Warning("     Run: cd wwwroot && npm run build");
        Log.Warning("");
        Log.Warning("  → Frontend will not be available until built");
    }

    // ── The app (/app) ──
    // Vite build in wwwroot/dist-app (base '/app/'). Static assets resolve here;
    // non-file /app/* client routes fall through to the SPA fallback below, which
    // returns dist-app/index.html. Independent of dist/: either may exist on
    // its own. In Development this block does not run — the app's Vite dev
    // server serves /app (no .NET change needed for dev).
    if (Directory.Exists(distAppPath))
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(distAppPath),
            RequestPath = "/app",
            OnPrepareResponse = ctx =>
            {
                // Same cache policy as the public pages: hashed assets + fonts
                // immutable for a year; everything else (index.html) no-cache.
                var file = ctx.File.Name;
                if (file.Contains("-") && (file.EndsWith(".js") || file.EndsWith(".css")))
                {
                    ctx.Context.Response.Headers.Append(
                        "Cache-Control",
                        "public,max-age=31536000,immutable"
                    );
                }
                else if (file.EndsWith(".woff") || file.EndsWith(".woff2"))
                {
                    ctx.Context.Response.Headers.Append(
                        "Cache-Control",
                        "public,max-age=31536000,immutable"
                    );
                }
                else
                {
                    ctx.Context.Response.Headers.Append(
                        "Cache-Control",
                        "no-cache,no-store,must-revalidate"
                    );
                }
            }
        });

        Log.Information("  ✓ App configured: Serving /app from wwwroot/dist-app/");
    }
    else
    {
        Log.Information("  ⓘ App (/app) not built yet (wwwroot/dist-app/ absent)");
    }

    Log.Information("  Application:   {Url}", app.Urls.FirstOrDefault() ?? "http://localhost:5050");
    Log.Information("");
}

// Swagger lists every endpoint and lets anyone try them: development only.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Orchestrator API v1");
        c.RoutePrefix = "swagger";
    });
}

app.UseRequestLogging();
app.UseErrorHandling();

// WebSocket support (must be early in pipeline)
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

app.UseCors();

app.UseAuthentication();
app.UseAuthorization();

app.UseRateLimiter();

app.UseWebSocketProxy();

app.MapControllers();
app.MapHub<OrchestratorHub>("/hub/orchestrator");
app.MapHealthChecks("/health");
//app.MapHealthChecks("/health/wallet-ssh");

// =====================================================
// SPA Fallback (Production Only)
// =====================================================
// For client-side routing - return index.html for non-API routes
if (!app.Environment.IsDevelopment())
{
    app.MapFallback(async context =>
    {
        // Don't intercept API routes, SignalR hubs, Swagger, or health checks
        if (context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Path.StartsWithSegments("/hub") ||
            context.Request.Path.StartsWithSegments("/swagger") ||
            context.Request.Path.StartsWithSegments("/health"))
        {
            context.Response.StatusCode = 404;
            return;
        }

        // /app/* client routes belong to the app (wwwroot/dist-app); every other
        // non-API route gets the landing page (wwwroot/dist). Static assets for both
        // are served above; this only handles non-file client routes. MapFallback is terminal, so this single
        // delegate must cover both — do not add a second fallback.
        var appDistDir = context.Request.Path.StartsWithSegments("/app") ? "dist-app" : "dist";
        var indexPath = Path.Combine(
            app.Environment.ContentRootPath,
            "wwwroot",
            appDistDir,
            "index.html"
        );

        if (File.Exists(indexPath))
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.Append("Cache-Control", "no-cache,no-store,must-revalidate");
            await context.Response.SendFileAsync(indexPath);
        }
        else
        {
            context.Response.StatusCode = 503;
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(@"
<!DOCTYPE html>
<html>
<head>
    <title>DeCloud - Not Built</title>
    <style>
        body { 
            font-family: system-ui, -apple-system, sans-serif; 
            max-width: 600px; 
            margin: 100px auto; 
            padding: 20px;
            background: #1a1a1a;
            color: #fff;
        }
        .error { 
            background: #ff4444; 
            padding: 20px; 
            border-radius: 8px; 
            margin-bottom: 20px;
        }
        .instructions { 
            background: #333; 
            padding: 20px; 
            border-radius: 8px;
            font-family: monospace;
        }
        h1 { color: #ff4444; }
        code { 
            background: #000; 
            padding: 2px 6px; 
            border-radius: 3px; 
        }
    </style>
</head>
<body>
    <div class='error'>
        <h1>⚠️ Frontend Not Built</h1>
        <p>The frontend application has not been built yet.</p>
    </div>
    <div class='instructions'>
        <p><strong>To build the frontend:</strong></p>
        <p>1. Navigate to frontend directory:</p>
        <p><code>cd wwwroot</code></p>
        <p>2. Install dependencies (first time only):</p>
        <p><code>npm install</code></p>
        <p>3. Build production bundle:</p>
        <p><code>npm run build</code></p>
        <p>4. Restart this server</p>
    </div>
</body>
</html>
");
        }
    });
}

// =====================================================
// Startup Banner
// =====================================================
if (app.Environment.IsDevelopment())
{
    Log.Information("  SignalR Hub:   {Url}/hub/orchestrator", app.Urls.FirstOrDefault() ?? "http://localhost:5050");
    Log.Information("  Health Check:  {Url}/health", app.Urls.FirstOrDefault() ?? "http://localhost:5050");
    Log.Information("");
}
else
{
    Log.Information("  SignalR Hub:   {Url}/hub/orchestrator", app.Urls.FirstOrDefault() ?? "http://localhost:5050");
    Log.Information("  Health Check:  {Url}/health", app.Urls.FirstOrDefault() ?? "http://localhost:5050");
    Log.Information("");
}

if (mongoDatabase != null)
{
    Log.Information("  Database:      MongoDB (persistent)");
}
else
{
    Log.Warning("  Database:      In-Memory (NON-PERSISTENT!)");
}

Log.Information("");
Log.Information("═══════════════════════════════════════════════════════════");

app.Run();