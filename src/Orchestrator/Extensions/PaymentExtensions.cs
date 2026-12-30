using MongoDB.Driver;
using Nethereum.Util;
using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Balance;
using Orchestrator.Services.Payment;
using Orchestrator.Services.Settlement;

namespace Orchestrator.Extensions;

/// <summary>
/// Extension methods for registering payment and billing services
/// Security-first approach with blockchain integration
/// </summary>
public static class PaymentExtensions
{
    /// <summary>
    /// Register payment and billing services
    /// </summary>
    public static IServiceCollection AddPaymentServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // =====================================================
        // CONFIGURATION VALIDATION (Security First)
        // =====================================================
        var paymentSection = configuration.GetSection("Payment");
        if (!paymentSection.Exists())
        {
            throw new InvalidOperationException(
                "Payment configuration section is missing. " +
                "Add 'Payment' section to appsettings.json");
        }

        // Bind and validate configuration
        services.Configure<PaymentConfig>(paymentSection);
        services.Configure<PricingConfig>(configuration.GetSection("Pricing"));
        services.AddOptions<BillingOptions>()
            .Bind(configuration.GetSection("Billing"))
            .Validate(o => o.PeriodicInterval > TimeSpan.Zero && o.InitialDelay >= TimeSpan.Zero
                           && o.MinimumPeriod >= TimeSpan.Zero,
                "Billing intervals must not be negative, and PeriodicInterval must be positive")
            .ValidateOnStart();

        // Add configuration validation on startup
        services.AddOptions<PaymentConfig>()
            .Bind(paymentSection)
            .ValidateDataAnnotations()
            .ValidateOnStart()
            .Validate(config =>
            {
                // Validate blockchain configuration
                if (string.IsNullOrWhiteSpace(config.ChainId))
                {
                    throw new ArgumentException("ChainId is required for blockchain integration");
                }

                if (string.IsNullOrWhiteSpace(config.RpcUrl))
                {
                    throw new ArgumentException("RpcUrl is required for blockchain integration");
                }

                if (string.IsNullOrWhiteSpace(config.EscrowContractAddress))
                {
                    throw new ArgumentException("EscrowContractAddress is required: without it, USDC from the old contract would count as credits bought");
                }

                if (string.IsNullOrWhiteSpace(config.UsdcTokenAddress))
                {
                    throw new ArgumentException("UsdcTokenAddress is required");
                }

                if (!string.IsNullOrWhiteSpace(config.PayoutContractAddress) &&
                    !config.PayoutContractAddress.IsValidEthereumAddressHexFormat())
                {
                    throw new ArgumentException("PayoutContractAddress is not an address");
                }

                if (config.PlatformFeeRatio < 0m || config.PlatformFeeRatio >= 1m)
                {
                    throw new ArgumentException("PlatformFeeRatio must be at least 0 and below 1");
                }

                if (config.RelayShareRatio < 0m || config.RelayShareRatio >= 1m)
                {
                    throw new ArgumentException("RelayShareRatio must be at least 0 and below 1");
                }

                // Validate orchestrator wallet (critical for settlements)
                if (string.IsNullOrWhiteSpace(config.OrchestratorWalletAddress) ||
                    config.OrchestratorWalletAddress == "0x0000000000000000000000000000000000000000")
                {
                    throw new ArgumentException(
                        "Valid OrchestratorWalletAddress is required. " +
                        "Cannot use null address (0x000...000)");
                }

                // SECURITY: Never commit private key, must use environment variable
                if (string.IsNullOrWhiteSpace(config.OrchestratorPrivateKey))
                {
                    throw new ArgumentException(
                        "OrchestratorPrivateKey is required for signing settlement transactions. " +
                        "MUST be set via environment variable, NEVER commit to source control!");
                }

                if (config.OrchestratorPrivateKey == "_NEVER_COMMIT_THIS_USE_ENV_VAR_")
                {
                    throw new ArgumentException(
                        "OrchestratorPrivateKey placeholder detected. " +
                        "Set actual private key via environment variable.");
                }

                // Validate confirmation requirements
                if (config.RequiredConfirmations <= 0)
                {
                    throw new ArgumentException("RequiredConfirmations must be positive");
                }

                // Validate settlement configuration
                if (config.MinSettlementAmount <= 0)
                {
                    throw new ArgumentException("MinSettlementAmount must be positive");
                }

                if (config.SettlementInterval <= TimeSpan.Zero)
                {
                    throw new ArgumentException("SettlementInterval must be positive");
                }

                return true;
            }, "Payment configuration is invalid");

        // Create singleton instance with validated configuration
        var paymentConfig = new PaymentConfig();
        paymentSection.Bind(paymentConfig);
        services.AddSingleton(paymentConfig);

        // PricingConfig singleton — mirrors PaymentConfig pattern so consumers
        // can inject PricingConfig directly without the IOptions<> wrapper.
        // Existing consumers (VmService, NodeMarketplaceService, NodeService)
        // still use IOptions<PricingConfig> and continue to work because
        // Configure<PricingConfig> above also registered the options binding.
        var pricingConfig = new PricingConfig();
        configuration.GetSection("Pricing").Bind(pricingConfig);
        services.AddSingleton(pricingConfig);

        // =====================================================
        // SERVICE REGISTRATION
        // =====================================================

        // BalanceService - handles blance tracking
        services.AddSingleton<IBalanceService, BalanceService>();
        // Blockchain Service - handles ALL Web3 interactions
        services.AddSingleton<IBlockchainService, BlockchainService>();

        // The ledger of charges and settlements, kept in MongoDB
        services.AddSingleton(sp => new UsageLedger(sp.GetService<IMongoDatabase>()));
        // Credits bought by users; with the charges above, the whole book
        services.AddSingleton(sp => new CreditLedger(sp.GetService<IMongoDatabase>()));

        // Spending and earnings per day, week or month
        services.AddSingleton<StatisticsService>();

        // Settlement Service - handles usage tracking and settlements
        services.AddSingleton<ISettlementService, SettlementService>();
        services.AddSingleton<LedgerCheckService>();
        services.AddSingleton<BooksCheckService>();

        // =====================================================
        // BACKGROUND SERVICES (Order matters for dependency resolution)
        // =====================================================

        // 2. Billing Service — bills users based on node heartbeat liveness.
        //    Pauses billing when the host heartbeat goes stale; resumes when
        //    fresh heartbeats return. It warns the owner when their credit gets low
        //    (BillingOptions.LowCreditWarning) and stops the VM when it is used up.
        services.AddSingleton<BillingService>();
        services.AddHostedService(sp => sp.GetRequiredService<BillingService>());
        services.AddHostedService<OnChainSettlementService>();
        // Reads the chain for USDC sent to the company wallet and adds the credits.
        services.AddHostedService<CreditPurchaseService>();

        // 3. Settlement Service - batches payments to nodes (commented out for now)
        // services.AddHostedService<SettlementService>();

        return services;
    }
}