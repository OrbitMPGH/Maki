using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Maki.Api.Auth;

public static class AuthServiceCollectionExtensions {
    public static IServiceCollection AddMakiAuth(this IServiceCollection services, AppPaths paths, OidcRuntimeOptions oidc) {
        services.AddSingleton<AuthRuntimeOptions>();
        services.AddSingleton(oidc);

        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(paths.DataProtectionKeysDir))

            .SetApplicationName("Maki");
        services.AddIdentityCore<MakiUser>(o => {

                o.Password.RequiredLength = 10;
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequiredUniqueChars = 1;

                o.User.RequireUniqueEmail = false;
                o.SignIn.RequireConfirmedEmail = false;
                o.SignIn.RequireConfirmedAccount = false;
                o.Lockout.AllowedForNewUsers = true;
                o.Tokens.AuthenticatorTokenProvider = TokenOptions.DefaultAuthenticatorProvider;
            })
            .AddEntityFrameworkStores<MakiDbContext>()
            .AddSignInManager()
            .AddDefaultTokenProviders()
            .AddErrorDescriber<LocalizedIdentityErrorDescriber>();

        services.AddOptions<IdentityOptions>().Configure<AuthRuntimeOptions>(ApplyLockout);

        services.Configure<PasswordHasherOptions>(o => o.IterationCount = 210_000);

        services.TryAddScoped<ISecurityStampValidator, SecurityStampValidator<MakiUser>>();
        services.TryAddScoped<ITwoFactorSecurityStampValidator, TwoFactorSecurityStampValidator<MakiUser>>();
        services.Configure<SecurityStampValidatorOptions>(o =>

            o.ValidationInterval = Mins(1));
        services.AddAuthentication(AuthSchemes.Adaptive)
            .AddPolicyScheme(
            AuthSchemes.Adaptive, AuthSchemes.Adaptive,
            o => o.ForwardDefaultSelector = ctx => ctx.Request.Headers.ContainsKey(ApiKeyAuthenticationHandler.HeaderName) ? AuthSchemes.ApiKey : IdentityConstants.ApplicationScheme)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthSchemes.ApiKey, null)
            .AddCookie(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.TwoFactorUserIdScheme, o => {

                o.Cookie.Name = "Maki.TwoFactorUserId";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = Mins(10);
            })
            .AddCookie(IdentityConstants.TwoFactorRememberMeScheme, o => {
                o.Cookie.Name = "Maki.TwoFactorRememberMe";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = Days(30);

                o.Events.OnValidatePrincipal = SecurityStampValidator.ValidateAsync<ITwoFactorSecurityStampValidator>;
            })

            .AddCookie(IdentityConstants.ExternalScheme, o => {
                o.Cookie.Name = "Maki.External";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.ExpireTimeSpan = Mins(10);
            });

        if (oidc.Enabled)
            services.AddAuthentication().AddOpenIdConnect(AuthSchemes.Oidc, o => {
                o.Authority = oidc.Authority;
                o.ClientId = oidc.ClientId;
                o.ClientSecret = oidc.ClientSecret.Length > 0 ? oidc.ClientSecret : null;

                o.RequireHttpsMetadata = oidc.AuthorityIsHttps;

                o.ResponseType = OpenIdConnectResponseType.Code;
                o.UsePkce = true;

                o.ResponseMode = OpenIdConnectResponseMode.Query;

                o.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable;

                o.CallbackPath = OidcRuntimeOptions.CallbackPath;
                o.CorrelationCookie.SameSite = SameSiteMode.Lax;
                o.NonceCookie.SameSite = SameSiteMode.Lax;

                o.SaveTokens = false;
                o.GetClaimsFromUserInfoEndpoint = true;
                o.MapInboundClaims = false;
                o.Scope.Clear();
                o.Scope.Add("openid");
                foreach (var scope in oidc.Scopes) o.Scope.Add(scope);

                o.SignInScheme = IdentityConstants.ExternalScheme;
                o.Events.OnRemoteFailure = ctx => {

                    ctx.HandleResponse();
                    ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Maki.Api.Auth.Oidc")
                        .LogWarning(ctx.Failure, "Single sign-on remote failure");
                    ctx.Response.Redirect("/login?ssoError=" + SsoErrorCodes.Fallback);
                    return Task.CompletedTask;
                };
            });

        foreach (var scheme in new[] {
            IdentityConstants.TwoFactorUserIdScheme, IdentityConstants.TwoFactorRememberMeScheme, IdentityConstants.ExternalScheme})
            services.AddOptions<CookieAuthenticationOptions>(scheme)
                .Configure<AuthRuntimeOptions>((o, auth) => o.Cookie.SecurePolicy = SecurePolicy(auth));
        if (oidc.Enabled)
            services.AddOptions<OpenIdConnectOptions>(AuthSchemes.Oidc)
                .Configure<AuthRuntimeOptions>((o, auth) => {
                    o.CorrelationCookie.SecurePolicy = SecurePolicy(auth);
                    o.NonceCookie.SecurePolicy = SecurePolicy(auth);
                });
        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
            .Configure<AuthRuntimeOptions>((o, auth) => {
                o.Cookie.Name = "Maki.Session";
                o.Cookie.HttpOnly = true;
                o.Cookie.Path = "/";

                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = SecurePolicy(auth);
                o.SlidingExpiration = true;
                o.ExpireTimeSpan = auth.SessionLifetime;

                o.Events.OnRedirectToLogin = ctx => {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                o.Events.OnRedirectToAccessDenied = ctx => {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
                o.Events.OnValidatePrincipal = SecurityStampValidator.ValidatePrincipalAsync;
                o.Events.OnSigningIn = ctx => {
                    AccountCredentials.StampSignIn(ctx.HttpContext, ctx.Properties, TimeProvider.System);
                    return Task.CompletedTask;
                };
            });
        services.AddAuthorization(o => o.AddMakiPolicies());
        services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
        services.AddScoped<AdminGuard>();

        services.AddScoped<DataScope>();
        services.AddScoped<OidcSignInService>();
        services.AddScoped<OidcLoginIssuerRepairService>();
        services.AddScoped<CurrentUserContext>();
        services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<CurrentUserContext>());
        services.AddScoped<AuthEventLogger>();
        services.AddAntiforgery(o => {
            o.HeaderName = AntiforgeryCookieFilter.HeaderName;

            o.Cookie.Name = "Maki.Antiforgery";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<LoginRateLimiter>();
        return services;
    }

    static CookieSecurePolicy SecurePolicy(AuthRuntimeOptions auth) =>
        auth.RequireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    public static void ApplyLockout(IdentityOptions o, AuthRuntimeOptions auth) {
        o.Lockout.MaxFailedAccessAttempts = auth.LockoutMaxAttempts > 0 ? auth.LockoutMaxAttempts : int.MaxValue;
        o.Lockout.DefaultLockoutTimeSpan = auth.LockoutDuration;
        o.Lockout.AllowedForNewUsers = true;
    }
}
