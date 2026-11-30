using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using EffortlessInsight.Api.Data;
using EffortlessInsight.Api.Data.Entities;
using EffortlessInsight.Api.Services;
using EffortlessInsight.Api.Services.Auth;
using EffortlessInsight.Api.Services.Storage;
using EffortlessInsight.Api.Jobs;
using EffortlessInsight.Api.Services.Organizations;
using EffortlessInsight.Api.Services.Notices;
using EffortlessInsight.Api.Services.Workflows;
using EffortlessInsight.Api.Features.Workflows.Services;
using EffortlessInsight.Api.Services.Collaboration;
using EffortlessInsight.Api.Services.Billing;
using EffortlessInsight.Api.Services.Analytics;
using EffortlessInsight.Api.Options;
using EffortlessInsight.Api.Filters;
using FluentValidation;
using Polly;
using Polly.Extensions.Http;
using FluentValidation.AspNetCore;
using Hangfire;
using Hangfire.Redis.StackExchange;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

namespace EffortlessInsight.Api.Extensions;

public static class ServiceExtensions
{
    public static IServiceCollection AddApplicationServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Register tenant context for defense-in-depth isolation
        services.AddScoped<ITenantContext, TenantContext>();

        // Register auth services
        services.AddScoped<IJwtService, JwtService>();
        services.AddScoped<ITwoFactorService, TwoFactorService>();
        // SMS provider selection (Sms:Provider): "2factor" for 2Factor.in OTP
        // delivery, anything else falls back to the console/dev provider.
        if (string.Equals(configuration["Sms:Provider"], "2factor", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<ISmsService, TwoFactorSmsService>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
            });
        }
        else
        {
            services.AddScoped<ISmsService, ConsoleSmsSer­vice>();
        }
        services.AddScoped<IOtpService, OtpService>();
        services.AddScoped<ISessionService, SessionService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IQrConfirmService, QrConfirmService>();
        services.AddScoped<IGeoLocationService, GeoLocationService>();
        services.AddSingleton<IPasswordStrengthService, PasswordStrengthService>();

        // Register application services
        services.AddScoped<INoticeService, NoticeServiceImpl>();
        services.AddScoped<INoticeServiceExtended, NoticeServiceImpl>();
        services.AddScoped<ICrossOrgNoticeVisibilityService, CrossOrgNoticeVisibilityService>();
        // Note: IOrganizationService and IUserService stub registrations removed
        // Real org management is in OrganizationManagementService
        // Real auth is in AuthService
        services.AddScoped<IAiServiceClient, AiServiceClientImpl>();
        services.AddScoped<IFileStorageService, S3FileStorageServiceImpl>();
        services.AddScoped<IFileStorageServiceExtended, S3FileStorageServiceImpl>();
        // IEmailService (Amazon SES) is registered in AddSesEmailServices
        services.AddScoped<IAuditService, AuditServiceImpl>();

        // Register organization management services
        services.AddScoped<IGstinValidatorService, GstinValidatorService>();
        services.AddScoped<ICurrentOrganizationService, CurrentOrganizationService>();
        services.AddScoped<IOrganizationManagementService, OrganizationManagementService>();
        services.AddScoped<IOrganizationDataMigrationService, OrganizationDataMigrationService>();
        services.AddScoped<IDataExportService, DataExportService>();
        services.AddScoped<ICaAccessService, CaAccessService>();
        services.AddScoped<ICaGstinAuthorizationService, CaGstinAuthorizationService>();
        services.AddScoped<ICaClientService, CaClientService>();
        services.AddScoped<ICaBoGstinLinkService, CaBoGstinLinkService>();
        services.AddScoped<IGstinLimitEnforcementService, GstinLimitEnforcementService>();

        // Register GSTN integration services
        services.AddScoped<Services.GstnIntegration.IGstnConnectionService, Services.GstnIntegration.GstnConnectionService>();
        services.AddScoped<Services.GstnIntegration.IGstnAuthService, Services.GstnIntegration.GstnAuthService>();
        services.AddScoped<Services.GstnIntegration.IGstnNoticeService, Services.GstnIntegration.GstnNoticeService>();
        services.AddScoped<Services.GstnIntegration.IGspClient, Services.GstnIntegration.WhiteBooksGspClient>();

        // Register GST Sync services (Chrome Extension / Desktop Agent integration)
        services.AddScoped<Services.GstSync.IGstinLinkService, Services.GstSync.GstinLinkService>();
        services.AddScoped<Services.GstSync.IGstSyncNotificationService, Services.GstSync.GstSyncNotificationService>();
        services.AddScoped<Services.GstSync.IGstClientService, Services.GstSync.GstClientService>();
        services.AddScoped<Services.GstSync.IGstSyncService, Services.GstSync.GstSyncService>();
        services.AddScoped<Services.GstSync.IGstNoticeRawService, Services.GstSync.GstNoticeRawService>();
        services.AddScoped<Services.GstSync.IGstExtensionService, Services.GstSync.GstExtensionService>();
        services.AddSingleton<Jobs.GstSyncNotificationJobs>();

        // Register notice services
        services.AddScoped<IFileValidationService, FileValidationService>();
        services.AddScoped<INoticeWorkflowService, NoticeWorkflowService>();
        services.AddScoped<IZipProcessingService, ZipProcessingService>();
        services.AddScoped<INoticeResponseDraftService, NoticeResponseDraftService>();
        services.AddScoped<INoticeBroadcastService, NoticeBroadcastService>();

        // Register workflow engine services
        services.AddScoped<IWorkflowEngineService, WorkflowEngineService>();
        services.AddScoped<IConditionEvaluator, ConditionEvaluator>();
        services.AddScoped<IAssignmentEngineService, AssignmentEngineService>();
        services.AddScoped<IApprovalService, ApprovalService>();

        // Register Task & Collaboration services
        services.AddScoped<ITaskService, TaskService>();
        services.AddScoped<ICommentService, CommentService>();
        services.AddScoped<IDocumentRequestService, DocumentRequestService>();
        services.AddScoped<IActivityService, ActivityService>();
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<ITimeTrackingService, TimeTrackingService>();

        // Register background jobs
        services.AddScoped<Jobs.OrganizationJobs>();
        services.AddScoped<INoticeProcessingJob, Jobs.NoticeProcessingJob>();
        services.AddScoped<Jobs.WorkflowSlaMonitorJob>();
        services.AddScoped<Jobs.OverdueNotificationJob>();
        services.AddScoped<Jobs.DataRetentionJob>();
        services.AddScoped<Jobs.ScheduledReportJob>();
        services.AddScoped<Jobs.GstnJobs>();

        // Register billing services
        services.AddScoped<IPlanService, PlanService>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddScoped<IUsageService, UsageService>();

        // In-app support tickets
        services.AddScoped<Services.Support.ISupportTicketService, Services.Support.SupportTicketService>();

        // Visitor & user activity analytics
        services.AddScoped<Services.Analytics.IActivityTrackingService, Services.Analytics.ActivityTrackingService>();
        services.AddScoped<ICouponService, CouponService>();
        services.AddScoped<IRazorpayService, RazorpayService>();
        services.AddScoped<IInvoiceService, InvoiceService>();
        services.AddScoped<IBillingNotificationService, BillingNotificationService>();
        services.AddScoped<IPaymentMethodService, PaymentMethodService>();
        services.AddScoped<IFeatureAccessService, FeatureAccessService>();
        services.AddScoped<Jobs.BillingJobs>();

        // Register filters
        services.AddScoped<InternalApiKeyAuthFilter>();

        // Register encryption service for PII field-level encryption
        services.AddSingleton<Services.Encryption.IFieldEncryptionService, Services.Encryption.FieldEncryptionService>();

        // Register malware scanning service
        var clamAvEnabled = configuration.GetValue<bool>("ClamAV:Enabled");
        if (clamAvEnabled)
        {
            services.AddSingleton<Services.Security.IMalwareScanService, Services.Security.ClamAvScanService>();
        }
        else
        {
            services.AddSingleton<Services.Security.IMalwareScanService, Services.Security.StubMalwareScanService>();
        }

        // Register export services
        services.AddScoped<Services.Export.IExportService, Services.Export.ExportService>();

        // Register reporting services (GAP-RPT-003, GAP-RPT-006)
        services.AddScoped<Services.Reporting.IReportBuilderService, Services.Reporting.ReportBuilderService>();
        services.AddScoped<Services.Reporting.IReportQueryBuilder, Services.Reporting.ReportQueryBuilder>();
        services.AddScoped<Services.Reporting.IReportExportService, Services.Reporting.ReportExportService>();
        services.AddScoped<Services.Reporting.IComplianceReportService, Services.Reporting.ComplianceReportService>();
        services.AddScoped<Services.Reporting.IReportsOverviewService, Services.Reporting.ReportsOverviewService>();

        // Register analytics services (GAP-RPT-001, GAP-RPT-002)
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddScoped<INoticeAnalyticsService, NoticeAnalyticsService>();
        services.AddScoped<IUserPerformanceService, UserPerformanceService>();

        // Register AI Chat services
        services.AddScoped<Services.AIChat.IPromptBuilderService, Services.AIChat.PromptBuilderService>();
        services.AddScoped<Services.AIChat.IConversationService, Services.AIChat.ConversationService>();
        services.AddScoped<Services.AIChat.IContextRetrievalService, Services.AIChat.ContextRetrievalService>();
        services.AddScoped<Services.AIChat.IConversationMemoryService, Services.AIChat.ConversationMemoryService>();
        services.AddScoped<Services.AIChat.IAIChatService, Services.AIChat.AIChatService>();
        services.AddScoped<Services.AIChat.IChatRateLimiter, Services.AIChat.ChatRateLimiter>();
        services.AddScoped<Services.AIChat.Providers.IAIProvider, Services.AIChat.Providers.OpenAIProvider>();

        // Register app-wide assistant gateway services
        services.AddScoped<Services.Assistant.IAssistantService, Services.Assistant.AssistantService>();
        services.AddScoped<Services.Assistant.IAssistantRateLimiter, Services.Assistant.AssistantRateLimiter>();

        return services;
    }

    public static IServiceCollection AddBillingServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Configure Razorpay options
        services.Configure<RazorpayOptions>(configuration.GetSection(RazorpayOptions.SectionName));

        // Configure Billing options
        services.Configure<BillingOptions>(configuration.GetSection(BillingOptions.SectionName));

        // Configure Data Retention options
        services.Configure<Jobs.DataRetentionOptions>(
            configuration.GetSection(Jobs.DataRetentionOptions.SectionName));

        // Configure AI Chat options
        services.Configure<AIChatOptions>(configuration.GetSection(AIChatOptions.SectionName));

        // Configure app-wide Assistant options
        services.Configure<AssistantOptions>(configuration.GetSection(AssistantOptions.SectionName));

        return services;
    }

    public static IServiceCollection AddIdentityServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddIdentity<ApplicationUser, ApplicationRole>(options =>
        {
            // Password settings
            options.Password.RequireDigit = true;
            options.Password.RequireLowercase = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireNonAlphanumeric = true;
            options.Password.RequiredLength = 8;
            options.Password.RequiredUniqueChars = 4;

            // Lockout settings (handled manually in AuthService for more control)
            options.Lockout.AllowedForNewUsers = false;

            // User settings
            options.User.RequireUniqueEmail = true;
            options.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@+";

            // SignIn settings
            options.SignIn.RequireConfirmedEmail = false; // We handle this in AuthService
            options.SignIn.RequireConfirmedPhoneNumber = false;
        })
        .AddEntityFrameworkStores<ApplicationDbContext>()
        .AddDefaultTokenProviders();

        // Register BCrypt password hasher (replaces default PBKDF2)
        // Provides memory-hard hashing resistant to GPU/ASIC attacks with work factor 12
        services.AddScoped<IPasswordHasher<ApplicationUser>, Services.Auth.SecurePasswordHasher<ApplicationUser>>();

        return services;
    }

    public static IServiceCollection AddAuthenticationServices(this IServiceCollection services, IConfiguration configuration)
    {
        var jwtSettings = configuration.GetSection("Jwt");
        var rsaPrivateKeyPem = jwtSettings["RsaPrivateKey"];
        var rsaPublicKeyPem = jwtSettings["RsaPublicKey"];
        var symmetricSecret = jwtSettings["Secret"];

        // Determine signing key based on configuration
        SecurityKey signingKey;
        bool useAsymmetric = !string.IsNullOrEmpty(rsaPublicKeyPem);

        if (useAsymmetric)
        {
            // Use RS256 with RSA public key for token validation
            var rsa = System.Security.Cryptography.RSA.Create();
            rsa.ImportFromPem(rsaPublicKeyPem!.AsSpan());
            signingKey = new RsaSecurityKey(rsa);
        }
        else
        {
            // Fallback to HS256 with symmetric key
            if (string.IsNullOrEmpty(symmetricSecret))
            {
                throw new InvalidOperationException("JWT configuration error: Either RSA keys or symmetric Secret must be configured");
            }
            signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(symmetricSecret));
        }

        // Configure OAuth options
        services.Configure<OAuthOptions>(configuration.GetSection(OAuthOptions.SectionName));
        var oauthOptions = configuration.GetSection(OAuthOptions.SectionName).Get<OAuthOptions>() ?? new OAuthOptions();

        var authBuilder = services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            // Disable default claim type mapping so JWT claims are preserved as-is
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = jwtSettings["Issuer"],
                ValidAudience = jwtSettings["Audience"],
                IssuerSigningKey = signingKey,
                ClockSkew = TimeSpan.Zero,
                // Map standard claim names
                NameClaimType = "name",
                RoleClaimType = "role"
            };

            // SignalR sends JWT via query string since WebSockets don't support headers
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                    {
                        context.Token = accessToken;
                    }
                    return Task.CompletedTask;
                },

                // Reject access tokens whose session was logged out (logout, password change, etc.)
                OnTokenValidated = async context =>
                {
                    if (!Guid.TryParse(context.Principal?.FindFirst("session_id")?.Value, out var sessionId)) return;

                    var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
                    var isActive = await db.UserSessions.AsNoTracking()
                        .AnyAsync(s => s.Id == sessionId && s.RevokedAt == null);

                    if (!isActive)
                        context.Fail("SESSION_REVOKED");
                }
            };
        });

        // Add Google OAuth if configured
        if (oauthOptions.Google.IsConfigured)
        {
            authBuilder.AddGoogle("Google", options =>
            {
                options.ClientId = oauthOptions.Google.ClientId;
                options.ClientSecret = oauthOptions.Google.ClientSecret;
                options.CallbackPath = "/api/auth/callback/google";
                options.SaveTokens = true;
                options.Scope.Add("email");
                options.Scope.Add("profile");
                options.ClaimActions.MapJsonKey("picture", "picture");
            });
        }

        // Add Microsoft OAuth if configured
        if (oauthOptions.Microsoft.IsConfigured)
        {
            authBuilder.AddMicrosoftAccount("Microsoft", options =>
            {
                options.ClientId = oauthOptions.Microsoft.ClientId;
                options.ClientSecret = oauthOptions.Microsoft.ClientSecret;
                options.CallbackPath = "/api/auth/callback/microsoft";
                options.SaveTokens = true;
                options.Scope.Add("email");
                options.Scope.Add("profile");
            });
        }

        services.AddAuthorization(options =>
        {
            options.AddPolicy("RequireOwner", policy => policy.RequireRole("owner"));
            options.AddPolicy("RequireAdmin", policy => policy.RequireRole("owner", "admin"));
            options.AddPolicy("RequireManager", policy => policy.RequireRole("owner", "admin", "manager"));
        });

        return services;
    }

    public static IServiceCollection AddCachingServices(this IServiceCollection services, IConfiguration configuration)
    {
        var redisConnection = configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("Redis connection string not configured");

        services.AddStackExchangeRedisCache(options =>
        {
            options.Configuration = redisConnection;
            options.InstanceName = "EffortlessInsight:";
        });

        // Register IConnectionMultiplexer for direct Redis access with retry support
        var configOptions = ConfigurationOptions.Parse(redisConnection);
        configOptions.AbortOnConnectFail = false;
        services.AddSingleton<IConnectionMultiplexer>(sp =>
            ConnectionMultiplexer.Connect(configOptions));

        return services;
    }

    public static IServiceCollection AddBackgroundJobServices(this IServiceCollection services, IConfiguration configuration)
    {
        var redisConnection = configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("Redis connection string not configured");

        var hangfireConfigOptions = ConfigurationOptions.Parse(redisConnection);
        hangfireConfigOptions.AbortOnConnectFail = false;
        services.AddHangfire(config =>
        {
            config.UseRedisStorage(ConnectionMultiplexer.Connect(hangfireConfigOptions), new RedisStorageOptions
            {
                Prefix = "hangfire:",
                SucceededListSize = 500,
                DeletedListSize = 500
            });
        });

        services.AddHangfireServer(options =>
        {
            options.WorkerCount = Environment.ProcessorCount * 2;
            options.Queues = ["critical", "default", "low"];
        });

        return services;
    }

    public static IServiceCollection AddAwsServices(this IServiceCollection services, IConfiguration configuration)
    {
        var awsSection = configuration.GetSection("AWS");
        var region = awsSection["Region"] ?? "ap-south-1";
        var accessKeyId = awsSection["AccessKeyId"];
        var secretAccessKey = awsSection["SecretAccessKey"];

        // Register S3 client with explicit credentials if provided
        services.AddSingleton<IAmazonS3>(sp =>
        {
            var config = new AmazonS3Config
            {
                RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region)
            };

            if (!string.IsNullOrEmpty(accessKeyId) && !string.IsNullOrEmpty(secretAccessKey))
            {
                // Use explicit credentials from config
                var credentials = new BasicAWSCredentials(accessKeyId, secretAccessKey);
                return new AmazonS3Client(credentials, config);
            }

            // Fall back to default credential chain (environment, IAM role, etc.)
            return new AmazonS3Client(config);
        });

        // Configure S3 storage options
        services.Configure<S3StorageOptions>(options =>
        {
            var s3Section = configuration.GetSection("AWS:S3");
            options.BucketName = s3Section["BucketName"] ?? "effortlessinsight-uploads";
            options.ReportsBucket = s3Section["ReportsBucket"] ?? "effortlessinsight-reports";
            options.Region = region;
            options.UploadUrlExpiryMinutes = 15;
            options.DownloadUrlExpiryMinutes = 15;
        });

        return services;
    }

    public static IServiceCollection AddHttpClientServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Configure AI Service options
        services.Configure<AiServiceOptions>(configuration.GetSection(AiServiceOptions.SectionName));

        // Get options for HttpClient configuration
        var aiOptions = configuration.GetSection(AiServiceOptions.SectionName).Get<AiServiceOptions>()
            ?? new AiServiceOptions();

        // AI Service HTTP Client with resilience policies
        services.AddHttpClient("AiService", client =>
        {
            var baseUrl = aiOptions.BaseUrl;
            if (string.IsNullOrEmpty(baseUrl))
            {
                baseUrl = "http://localhost:8000";
            }

            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = TimeSpan.FromSeconds(aiOptions.TimeoutSeconds);
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("User-Agent", "EffortlessInsight-API/1.0");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            // Allow self-signed certs in development
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        })
        .AddPolicyHandler(GetRetryPolicy(aiOptions))
        .AddPolicyHandler(GetCircuitBreakerPolicy());

        // Assistant gateway client: same AI service, but NO retry policy —
        // chat turns are user-interactive and streaming; retrying a half-read
        // SSE stream or re-sending a chat turn would duplicate LLM cost.
        var assistantOptions = configuration.GetSection(AssistantOptions.SectionName).Get<AssistantOptions>()
            ?? new AssistantOptions();
        services.AddHttpClient(Services.Assistant.AssistantService.HttpClientName, client =>
        {
            var baseUrl = string.IsNullOrEmpty(aiOptions.BaseUrl) ? "http://localhost:8000" : aiOptions.BaseUrl;
            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = TimeSpan.FromSeconds(assistantOptions.AiServiceTimeoutSeconds);
            client.DefaultRequestHeaders.Add("User-Agent", "EffortlessInsight-API/1.0");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        });

        // GeoLocation HTTP Client for IP geolocation lookups
        services.AddHttpClient("GeoLocation", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("User-Agent", "EffortlessInsight-API/1.0");
        });

        // OpenAI HTTP Client for AI Chat
        var aiChatOptions = configuration.GetSection(AIChatOptions.SectionName).Get<AIChatOptions>()
            ?? new AIChatOptions();

        services.AddHttpClient("OpenAI", client =>
        {
            client.BaseAddress = new Uri(aiChatOptions.OpenAI.BaseUrl);
            client.Timeout = TimeSpan.FromMinutes(5); // AI responses can take time
            client.DefaultRequestHeaders.Add("Authorization", $"Bearer {aiChatOptions.OpenAI.ResolveApiKey()}");
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("User-Agent", "EffortlessInsight-API/1.0");
        })
        .AddPolicyHandler(HttpPolicyExtensions
            .HandleTransientHttpError()
            .OrResult(msg => msg.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            .WaitAndRetryAsync(3, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt))));

        // Configure GSTN integration options
        services.Configure<GstnOptions>(configuration.GetSection(GstnOptions.SectionName));
        services.Configure<GspOptions>(configuration.GetSection(GspOptions.SectionName));

        // WhiteBooks GSP HTTP Client for GSTN portal integration
        var gspOptions = configuration.GetSection(GspOptions.SectionName).Get<GspOptions>()
            ?? new GspOptions();

        services.AddHttpClient<Services.GstnIntegration.WhiteBooksGspClient>(client =>
        {
            var whiteBooksConfig = gspOptions.WhiteBooks;
            var baseUrl = whiteBooksConfig.EffectiveBaseUrl;

            if (!string.IsNullOrEmpty(baseUrl))
            {
                client.BaseAddress = new Uri(baseUrl);
            }

            client.Timeout = TimeSpan.FromSeconds(whiteBooksConfig.TimeoutSeconds);
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("User-Agent", "EffortlessInsight-API/1.0");
        });

        return services;
    }

    private static IAsyncPolicy<HttpResponseMessage> GetRetryPolicy(AiServiceOptions options)
    {
        return HttpPolicyExtensions
            .HandleTransientHttpError()
            .OrResult(msg => msg.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            .WaitAndRetryAsync(
                options.MaxRetries,
                retryAttempt => TimeSpan.FromSeconds(
                    Math.Pow(options.RetryDelaySeconds, retryAttempt)),
                onRetry: (outcome, timespan, retryAttempt, context) =>
                {
                    // Logging handled in the client itself
                });
    }

    private static IAsyncPolicy<HttpResponseMessage> GetCircuitBreakerPolicy()
    {
        return HttpPolicyExtensions
            .HandleTransientHttpError()
            .CircuitBreakerAsync(
                handledEventsAllowedBeforeBreaking: 5,
                durationOfBreak: TimeSpan.FromSeconds(30));
    }

    public static IServiceCollection AddValidators(this IServiceCollection services)
    {
        services.AddFluentValidationAutoValidation();
        services.AddValidatorsFromAssemblyContaining<Program>();

        return services;
    }
}

// Hangfire authorization filter for production
public class HangfireAuthorizationFilter : Hangfire.Dashboard.IDashboardAuthorizationFilter
{
    public bool Authorize(Hangfire.Dashboard.DashboardContext context)
    {
        // Get HttpContext from the AspNetCore context
        if (context is Hangfire.Dashboard.AspNetCoreDashboardContext aspNetContext)
        {
            return aspNetContext.HttpContext.User.Identity?.IsAuthenticated == true
                && aspNetContext.HttpContext.User.IsInRole("owner");
        }
        return false;
    }
}
