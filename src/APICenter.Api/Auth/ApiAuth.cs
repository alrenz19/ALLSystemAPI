using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;

namespace APICenter.Api.Auth;

public static class ApiAuth
{
    public const string AdminPolicy = "Admin", AdminScope = "apicenter:admin";

    /// <summary>Client ids that parse as a Guid are refused: they could be confused with a user id (sub).</summary>
    public static bool IsGuidShaped(string clientId) => Guid.TryParse(clientId, out _);

    /// <summary>Rate-limit partition for /connect/token and the reset routes: refresh calls by client (never by IP: shared NAT), everything else by IP.</summary>
    public static string AuthKey(string? grantType, string? clientId, string? ip) =>
        grantType == OpenIddict.Abstractions.OpenIddictConstants.GrantTypes.RefreshToken ? "rt:" + clientId : "ip:" + ip;

    /// <summary>
    /// Rate-limit partition for API calls: a user token per user AND client (one user cannot exhaust an app shared by many people),
    /// a client token per client, anything unauthenticated per IP.
    /// </summary>
    public static string ClientKey(System.Security.Claims.ClaimsPrincipal user, string? ip)
    {
        var client = user.FindFirst("client_id")?.Value;
        return user.UserGuid() is { } uid ? $"u:{uid}:{client}" : "c:" + (client ?? user.FindFirst("sub")?.Value ?? ip);
    }

    public static void AddApiAuth(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var auth = config.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions();
        services.Configure<AuthOptions>(config.GetSection("Auth"));

        // Factory for audit/outbox (own context), scoped context for Identity, OpenIddict and handlers.
        services.AddDbContextFactory<IdentityDb>((sp, o) => o.UseSqlServer(sp.GetRequiredService<IConfiguration>().GetConnectionString("Identity")), ServiceLifetime.Singleton);
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<IdentityDb>>().CreateDbContext());

        var pii = new PiiProtector(
            PiiProtector.ParseKey(config["APICENTER_PII_KEY"], "APICENTER_PII_KEY"),
            string.IsNullOrWhiteSpace(config["APICENTER_PII_KEY_PREVIOUS"]) ? null : PiiProtector.ParseKey(config["APICENTER_PII_KEY_PREVIOUS"], "APICENTER_PII_KEY_PREVIOUS"));
        services.AddSingleton<IEncryptionService>(pii);
        services.AddSingleton(new BlindIndex(PiiProtector.ParseKey(config["APICENTER_EMAIL_HASH_KEY"], "APICENTER_EMAIL_HASH_KEY")));
        services.AddScoped<AuditWriter>();

        services.AddScoped<IPasswordHasher<User>, Argon2PasswordHasher>(); // registered first so Identity keeps it
        services.AddIdentityCore<User>(o =>
        {
            o.Password.RequiredLength = PasswordPolicy.Min;
            o.Password.RequireDigit = o.Password.RequireLowercase = o.Password.RequireUppercase = o.Password.RequireNonAlphanumeric = false;
            o.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-";
            o.User.RequireUniqueEmail = false;
        }).AddRoles<Role>().AddEntityFrameworkStores<IdentityDb>();

        services.AddOpenIddict()
            .AddCore(o => o.UseEntityFrameworkCore().UseDbContext<IdentityDb>())
            .AddServer(o =>
            {
                o.SetTokenEndpointUris("/connect/token").SetRevocationEndpointUris("/connect/revoke");
                o.AllowPasswordFlow().AllowRefreshTokenFlow().AllowClientCredentialsFlow();
                o.SetAccessTokenLifetime(TimeSpan.FromMinutes(auth.AccessTokenMinutes));
                o.SetRefreshTokenLifetime(TimeSpan.FromMinutes(auth.RefreshIdleMinutes)); // idle window; the 12 h cap is checked on refresh
                o.UseReferenceRefreshTokens();                                          // stored hashed, revocable
                o.SetRefreshTokenReuseLeeway(TimeSpan.Zero);                            // a redeemed token presented again revokes the family
                var aspNet = o.UseAspNetCore().EnableTokenEndpointPassthrough();
                if (env.IsDevelopment() || env.IsEnvironment("Testing"))
                {
                    o.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
                    aspNet.DisableTransportSecurityRequirement();
                }
                else
                {
                    AddCerts(o, config, "SIGNING", (b, c) => b.AddSigningCertificate(c));
                    AddCerts(o, config, "ENCRYPTION", (b, c) => b.AddEncryptionCertificate(c));
                }

                // RFC 7009 2.1: revoking a refresh token also ends every token of the same grant (its access tokens)
                o.AddEventHandler<OpenIddictServerEvents.HandleRevocationRequestContext>(b => b
                    .UseInlineHandler(async c =>
                    {
                        if (c.GenericTokenPrincipal is { } p && p.HasTokenType(OpenIddictConstants.TokenTypeIdentifiers.RefreshToken) && p.GetAuthorizationId() is { Length: > 0 } authId)
                            await c.Transaction.GetHttpRequest()!.HttpContext.RequestServices.GetRequiredService<IOpenIddictTokenManager>().RevokeByAuthorizationIdAsync(authId, c.CancellationToken);
                    })
                    .SetOrder(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor.Order + 1)
                    .SetType(OpenIddict.Server.OpenIddictServerHandlerType.Custom));
                // one answer for unknown client_id, wrong secret and disabled client: no client id enumeration
                o.AddEventHandler<OpenIddictServerEvents.ApplyTokenResponseContext>(b => b.UseInlineHandler(c => { HideClientError(c.Response); return default; }).SetOrder(int.MinValue + 100_000).SetType(OpenIddict.Server.OpenIddictServerHandlerType.Custom));
                o.AddEventHandler<OpenIddictServerEvents.ApplyRevocationResponseContext>(b => b.UseInlineHandler(c => { HideClientError(c.Response); return default; }).SetOrder(int.MinValue + 100_000).SetType(OpenIddict.Server.OpenIddictServerHandlerType.Custom));
            })
            // check the token entry on every request: a revoked access token is refused at once, not at expiry
            .AddValidation(o => { o.UseLocalServer(); o.UseAspNetCore(); o.EnableTokenEntryValidation(); });

        services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(AdminPolicy, p => p.RequireAuthenticatedUser().RequireAssertion(c =>
                c.User.HasScope(AdminScope) && c.User.IsInRole(RoleNames.SystemAdmin) && c.User.UserGuid() is not null));

        var perClient = config.GetValue<int?>("RateLimit:PerClientPerMinute") ?? 600;
        var authPerIp = config.GetValue<int?>("RateLimit:AuthPerIpPerMinute") ?? 10;
        services.AddSingleton(new RefreshThrottle(config.GetValue<int?>("RateLimit:RefreshPerUserPerMinute") ?? 30));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.OnRejected = (ctx, _) =>
            {
                ctx.HttpContext.Response.Headers.RetryAfter = "60";
                return new ValueTask(ProblemMapping.WriteAsync(ctx.HttpContext, new ProblemInfo(429, ProblemCodes.RateLimited, RetryAfter: 60)));
            };
            // the token endpoint is past OpenIddict's request extraction here, so the grant type is known
            o.AddPolicy("auth", c =>
            {
                var r = c.GetOpenIddictServerRequest();
                var key = AuthKey(r?.GrantType, r?.ClientId, c.Connection.RemoteIpAddress?.ToString());
                return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = key.StartsWith("rt:", StringComparison.Ordinal) ? perClient : authPerIp, Window = TimeSpan.FromMinutes(1) });
            });
            // per instance by design (no shared store): effective limit is N times the setting
            o.AddPolicy("client", c => RateLimitPartition.GetFixedWindowLimiter(ClientKey(c.User, c.Connection.RemoteIpAddress?.ToString()),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perClient, Window = TimeSpan.FromMinutes(1) }));
        });
    }

    internal const string ClientErrorDescription = "The client credentials are invalid.";

    private static void HideClientError(OpenIddictResponse r)
    {
        if (r.Error != OpenIddictConstants.Errors.InvalidClient) return;
        r.ErrorDescription = ClientErrorDescription;
        r.ErrorUri = null; // the OpenIddict error code in the URI differs per cause
    }

    // APICENTER_{kind}_CERT (+ _NEXT during rotation): base64 PFX with its password
    private static void AddCerts(Microsoft.Extensions.DependencyInjection.OpenIddictServerBuilder o, IConfiguration config, string kind, Action<Microsoft.Extensions.DependencyInjection.OpenIddictServerBuilder, X509Certificate2> add)
    {
        var any = false;
        foreach (var suffix in new[] { "", "_NEXT" })
        {
            var b64 = config[$"APICENTER_{kind}_CERT{suffix}"];
            if (string.IsNullOrWhiteSpace(b64)) continue;
            add(o, X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(b64), config[$"APICENTER_{kind}_CERT_PASSWORD"], X509KeyStorageFlags.EphemeralKeySet));
            any = true;
        }
        if (!any) throw new InvalidOperationException($"APICENTER_{kind}_CERT is not set.");
    }
}
