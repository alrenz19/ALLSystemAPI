using System.Security.Cryptography;
using APICenter.Api.Auth;
using APICenter.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace APICenter.Api.Infrastructure;

/// <summary>
/// Bootstrap, run by a human on the server:
///   --seed-admin &lt;companyId&gt; --email &lt;e&gt; --name &lt;n&gt;     prints a one-time set-password token (console only, never logged)
///   --seed-client &lt;clientId&gt; --scopes apicenter:admin       prints the client secret once
/// </summary>
internal static class Cli
{
    public static bool IsCommand(string[] args) => args.Contains("--seed-admin") || args.Contains("--seed-client");

    public static async Task<int> RunAsync(IServiceProvider root, string[] args)
    {
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        try
        {
            if (Arg(args, "--seed-admin") is { } company) return await SeedAdmin(sp, company, Arg(args, "--email"), Arg(args, "--name"));
            if (Arg(args, "--seed-client") is { } client) return await SeedClient(sp, client, Arg(args, "--scopes"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Failed: {e.GetType().Name}"); // type only: messages can carry values
            return 1;
        }
        Console.Error.WriteLine("Usage: --seed-admin <companyId> --email <e> --name <n> | --seed-client <clientId> --scopes <a,b>");
        return 2;
    }

    private static string? Arg(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    private static async Task<int> SeedAdmin(IServiceProvider sp, string company, string? email, string? name)
    {
        var auth = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthOptions>>().Value;
        if (!CompanyIdRule.IsValid(company, auth.CompanyIdPattern) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(name))
        { Console.Error.WriteLine("companyId, --email and --name are required and must be valid."); return 2; }
        var db = sp.GetRequiredService<IdentityDb>();
        var enc = sp.GetRequiredService<IEncryptionService>();
        var um = sp.GetRequiredService<UserManager<User>>();
        var id = Guid.NewGuid();
        var user = new User
        {
            Id = id, UserName = company.Trim(), EmailHash = sp.GetRequiredService<BlindIndex>().Hash(email),
            EmailEnc = enc.Encrypt(email.Trim(), PiiContext.Of("Users", "EmailEnc", id)), FullNameEnc = enc.Encrypt(name.Trim(), PiiContext.Of("Users", "FullNameEnc", id)),
        };
        await using var tx = await db.Database.BeginTransactionAsync();
        var res = await um.CreateAsync(user);
        if (!res.Succeeded) { Console.Error.WriteLine("User was not created (duplicate or invalid)."); return 1; }
        await um.AddToRoleAsync(user, RoleNames.SystemAdmin);
        var token = await sp.GetRequiredService<PasswordResetService>().IssueAsync(user, "password-set", null, default, queueEmail: false);
        await tx.CommitAsync();
        Console.WriteLine("Admin created. One-time set-password token (confirm at POST /api/v1/auth/password-reset/confirm):");
        Console.WriteLine(token);
        return 0;
    }

    private static async Task<int> SeedClient(IServiceProvider sp, string clientId, string? scopesArg)
    {
        var scopes = (scopesArg ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (scopes.Length == 0) { Console.Error.WriteLine("--scopes is required."); return 2; }
        var apps = sp.GetRequiredService<IOpenIddictApplicationManager>();
        var scopeManager = sp.GetRequiredService<IOpenIddictScopeManager>();
        if (await apps.FindByClientIdAsync(clientId) is not null) { Console.Error.WriteLine("Client already exists."); return 1; }
        foreach (var s in scopes)
            if (await scopeManager.FindByNameAsync(s) is null)
                await scopeManager.CreateAsync(new OpenIddictScopeDescriptor { Name = s, DisplayName = s });
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var d = new OpenIddictApplicationDescriptor { ClientId = clientId, DisplayName = clientId, ClientType = ClientTypes.Confidential, ClientSecret = secret };
        d.Permissions.UnionWith([Permissions.Endpoints.Token, Permissions.Endpoints.Revocation, Permissions.GrantTypes.Password, Permissions.GrantTypes.RefreshToken]);
        foreach (var s in scopes) d.Permissions.Add(Permissions.Prefixes.Scope + s);
        await apps.CreateAsync(d);
        Console.WriteLine("Client created. Secret (shown once, store it in the secret manager):");
        Console.WriteLine(secret);
        return 0;
    }
}
