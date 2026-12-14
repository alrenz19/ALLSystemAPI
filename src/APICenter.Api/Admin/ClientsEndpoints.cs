using System.Security.Cryptography;
using System.Text.Json;
using APICenter.Api.Auth;
using APICenter.Api.Infrastructure;
using APICenter.Identity;
using APICenter.Modules.Kit;
using FluentValidation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace APICenter.Api.Admin;

public sealed record CreateClientRequest(string? ClientId, string? DisplayName, string[]? GrantTypes, string[]? Scopes, bool? Confidential);
public sealed record PatchClientRequest(string? DisplayName, string[]? GrantTypes, string[]? Scopes, bool? IsActive);
public sealed record ClientDto(string ClientId, string? DisplayName, string[] GrantTypes, string[] Scopes, bool Confidential, bool IsActive,
    string? ClientSecret = null, string[]? Warnings = null, Guid? PendingApprovalId = null, string[]? PendingScopes = null);

public sealed class CreateClientValidator : AbstractValidator<CreateClientRequest>
{
    public CreateClientValidator()
    {
        RuleFor(x => x.ClientId).NotEmpty().Matches("^[a-z0-9][a-z0-9_-]{2,63}$")
            .Must(id => !ApiAuth.IsGuidShaped(id!)).WithMessage("clientId must not look like a GUID");
        RuleFor(x => x.DisplayName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.GrantTypes).NotEmpty();
        RuleForEach(x => x.GrantTypes).Must(ClientsEndpoints.Grants.Contains).WithMessage("grant type is not allowed");
        RuleFor(x => x.Scopes).NotNull();
    }
}

public sealed class PatchClientValidator : AbstractValidator<PatchClientRequest>
{
    public PatchClientValidator()
    {
        RuleFor(x => x.DisplayName!).NotEmpty().MaximumLength(200).When(x => x.DisplayName is not null);
        RuleForEach(x => x.GrantTypes!).Must(ClientsEndpoints.Grants.Contains).When(x => x.GrantTypes is not null).WithMessage("grant type is not allowed");
    }
}

internal static class ClientsEndpoints
{
    internal static readonly HashSet<string> Grants = [GrantTypes.Password, GrantTypes.ClientCredentials, GrantTypes.RefreshToken];

    public static void Map(RouteGroupBuilder admin)
    {
        var g = admin.MapGroup("/clients").WithTags("admin-clients");

        g.MapGet("/", async (IOpenIddictApplicationManager apps, CancellationToken ct) =>
        {
            var list = new List<ClientDto>();
            await foreach (var a in apps.ListAsync(null, null, ct)) list.Add(await ToDto(apps, a, null, ct));
            return Results.Ok(new { items = list });
        });

        g.MapGet("/{clientId}", async (string clientId, IOpenIddictApplicationManager apps, CancellationToken ct) =>
            Results.Ok(await ToDto(apps, await apps.FindByClientIdAsync(clientId, ct) ?? throw ApiProblem.NotFound(), null, ct)));

        g.MapPost("/", async (CreateClientRequest body, HttpContext ctx, IOpenIddictApplicationManager apps, IOpenIddictScopeManager scopes,
            IConfiguration cfg, IEnumerable<ModuleDefinition> modules, IdentityDb db, IEncryptionService enc, CancellationToken ct) =>
        {
            var confidential = body.Confidential ?? true;
            var grants = body.GrantTypes!.Distinct().ToArray();
            var scopeList = body.Scopes!.Distinct().ToArray();
            if (grants.Contains(GrantTypes.ClientCredentials) && !confidential) throw ApiProblem.Invalid("confidential", "client_credentials needs a confidential client");
            await CheckScopes(scopes, scopeList, grants.Contains(GrantTypes.ClientCredentials), ct);
            CheckMachineRead(cfg, modules, grants, scopeList);
            if (await apps.FindByClientIdAsync(body.ClientId!, ct) is not null) throw new ApiProblem(409, ProblemCodes.Duplicate);

            var d = new OpenIddictApplicationDescriptor
            {
                ClientId = body.ClientId, DisplayName = body.DisplayName!.Trim(),
                ClientType = confidential ? ClientTypes.Confidential : ClientTypes.Public,
            };
            var gated = scopeList.Where(NeedsSecondAdmin).ToArray();
            var live = scopeList.Except(gated).ToArray();
            ApplyPermissions(d, grants, live);
            string? secret = null;
            if (confidential) d.ClientSecret = secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await apps.CreateAsync(d, ct);
            var pending = await RequestScopesAsync(db, enc, ctx, body.ClientId!, gated, ct);
            await tx.CommitAsync(ct);
            ctx.Audit(body.ClientId, pending is null ? ["clientId", "displayName", "grantTypes", "scopes"] : ["clientId", "displayName", "grantTypes", "scopes", "pending"]);
            return Results.Created($"/api/v1/admin/clients/{body.ClientId}", new ClientDto(body.ClientId!, d.DisplayName, grants, live, confidential, true, secret, Warnings(grants, scopeList),
                pending?.Id, pending is null ? null : gated));
        }).WithValidation<CreateClientRequest>();

        g.MapMethods("/{clientId}", ["PATCH"], async (string clientId, PatchClientRequest body, HttpContext ctx, IOpenIddictApplicationManager apps,
            IOpenIddictScopeManager scopes, IOpenIddictTokenManager tokens, IOpenIddictAuthorizationManager auths,
            IConfiguration cfg, IEnumerable<ModuleDefinition> modules, IdentityDb db, IEncryptionService enc, CancellationToken ct) =>
        {
            var app = await apps.FindByClientIdAsync(clientId, ct) ?? throw ApiProblem.NotFound();
            var d = new OpenIddictApplicationDescriptor();
            await apps.PopulateAsync(d, app, ct);
            var (grants, scopeList) = Split(d);
            var (oldGrants, oldScopes) = (grants, scopeList);
            var fields = new List<string>();
            if (body.DisplayName is not null) { d.DisplayName = body.DisplayName.Trim(); fields.Add("displayName"); }
            if (body.GrantTypes is not null) { grants = [.. body.GrantTypes.Distinct()]; fields.Add("grantTypes"); }
            if (body.Scopes is not null) { scopeList = [.. body.Scopes.Distinct()]; fields.Add("scopes"); }
            var cc = grants.Contains(GrantTypes.ClientCredentials);
            if (cc && d.ClientType != ClientTypes.Confidential) throw ApiProblem.Invalid("grantTypes", "client_credentials needs a confidential client");
            await CheckScopes(scopes, scopeList, cc, ct);
            CheckMachineRead(cfg, modules, grants, scopeList);
            var gated = scopeList.Where(NeedsSecondAdmin).Except(oldScopes).ToArray(); // removing a scope stays one-admin
            scopeList = [.. scopeList.Except(gated)];
            ApplyPermissions(d, grants, scopeList);
            if (body.IsActive is { } active)
            {
                if (active) d.Properties.Remove("disabled"); else d.Properties["disabled"] = JsonSerializer.SerializeToElement(true);
                fields.Add("isActive");
            }
            var narrowed = body.IsActive == false || Narrowed(oldGrants, oldScopes, grants, scopeList);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await apps.UpdateAsync(app, d, ct);
            if (narrowed) await CancelPendingAsync(db, clientId, ctx.GetCaller().UserId!.Value, ct); // a waiting scope request must not outlive a disable or narrowing
            var pending = await RequestScopesAsync(db, enc, ctx, clientId, gated, ct);
            await tx.CommitAsync(ct);
            if (narrowed) // a removed scope or grant must not survive on refresh
            {
                var id = await apps.GetIdAsync(app, ct);
                await tokens.RevokeByApplicationIdAsync(id!, ct);       // refresh tokens now
                await auths.RevokeByApplicationIdAsync(id!, ct);        // access tokens stop at the next request via the Properties check
            }
            if (pending is not null) fields.Add("pending");
            ctx.Audit(clientId, fields);
            var dto = await ToDto(apps, app, null, ct);
            return pending is null ? Results.Ok(dto) : Results.Accepted($"/api/v1/admin/pending-actions/{pending.Id}", dto with { PendingApprovalId = pending.Id, PendingScopes = gated });
        }).WithValidation<PatchClientRequest>();

        g.MapPost("/{clientId}/secret", async (string clientId, HttpContext ctx, IOpenIddictApplicationManager apps, CancellationToken ct) =>
        {
            var app = await apps.FindByClientIdAsync(clientId, ct) ?? throw ApiProblem.NotFound();
            if (!await apps.HasClientTypeAsync(app, ClientTypes.Confidential, ct)) throw ApiProblem.Invalid("clientId", "public clients have no secret");
            var d = new OpenIddictApplicationDescriptor();
            await apps.PopulateAsync(d, app, ct);
            var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            d.ClientSecret = secret; // OpenIddict stores only its hash
            await apps.UpdateAsync(app, d, ct);
            ctx.Audit(clientId, ["clientSecret"]);
            return Results.Ok(await ToDto(apps, app, secret, ct)); // shown once
        });
    }

    /// <summary>
    /// Two-admin rule: `{system}:read` or `{system}:sensitive` of a system with plaintext PII is not given to a client by one admin.
    /// The client is saved without those scopes; they are added when a second admin approves.
    /// </summary>
    internal static bool NeedsSecondAdmin(string scope) =>
        ScopeEntitlements.NeedsGrant(scope) && MachineReadPolicy.IsPiiSystem(ScopeEntitlements.Split(scope)!.Value.Code);

    /// <summary>Queues a client_scope AdminApproval and mails the other admins. The caller owns the transaction. Null when nothing is gated.</summary>
    private static async Task<AdminApproval?> RequestScopesAsync(IdentityDb db, IEncryptionService enc, HttpContext ctx, string clientId, string[] gated, CancellationToken ct)
    {
        if (gated.Length == 0) return null;
        var a = new AdminApproval { Kind = AdminApprovalRules.ClientScope, ClientId = clientId, Scopes = string.Join(' ', gated), RequestedBy = ctx.GetCaller().UserId!.Value };
        db.AdminApprovals.Add(a);
        await db.SaveChangesAsync(ct);
        await ApprovalsAdminEndpoints.NotifyAdminsAsync(db, enc, a, ct);
        return a;
    }

    /// <summary>Rejects the client's pending client_scope requests. The caller owns the transaction.</summary>
    internal static Task<int> CancelPendingAsync(IdentityDb db, string clientId, Guid adminId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return db.AdminApprovals.Where(a => a.Kind == AdminApprovalRules.ClientScope && a.ClientId == clientId && a.Status == AdminApprovalRules.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AdminApprovalRules.Rejected).SetProperty(a => a.DecidedBy, adminId).SetProperty(a => a.DecidedAt, now), ct);
    }

    /// <summary>
    /// Second admin approved: the scopes join the client's permissions (same transaction as the decision). The machine-read rule is
    /// checked again on the final scope set (config may have changed since the request): 422 and nothing is added.
    /// </summary>
    internal static async Task AddScopesAsync(IOpenIddictApplicationManager apps, IConfiguration cfg, IEnumerable<ModuleDefinition> modules, string clientId,
        IEnumerable<string> scopes, CancellationToken ct)
    {
        var app = await apps.FindByClientIdAsync(clientId, ct) ?? throw ApiProblem.NotFound();
        var d = new OpenIddictApplicationDescriptor();
        await apps.PopulateAsync(d, app, ct);
        foreach (var s in scopes) d.Permissions.Add(Permissions.Prefixes.Scope + s);
        var (grants, all) = Split(d);
        CheckMachineRead(cfg, modules, grants, all);
        await apps.UpdateAsync(app, d, ct);
    }

    /// <summary>True when the update removes a grant type or scope the client held.</summary>
    internal static bool Narrowed(string[] oldGrants, string[] oldScopes, string[] grants, string[] scopes) =>
        oldGrants.Except(grants).Any() || oldScopes.Except(scopes).Any();

    private static void ApplyPermissions(OpenIddictApplicationDescriptor d, IEnumerable<string> grants, IEnumerable<string> scopes)
    {
        d.Permissions.Clear();
        d.Permissions.Add(Permissions.Endpoints.Token);
        d.Permissions.Add(Permissions.Endpoints.Revocation);
        foreach (var gt in grants) d.Permissions.Add(Permissions.Prefixes.GrantType + gt);
        foreach (var s in scopes) d.Permissions.Add(Permissions.Prefixes.Scope + s);
    }

    private static (string[] grants, string[] scopes) Split(OpenIddictApplicationDescriptor d) => (
        [.. d.Permissions.Where(p => p.StartsWith(Permissions.Prefixes.GrantType, StringComparison.Ordinal)).Select(p => p[Permissions.Prefixes.GrantType.Length..])],
        [.. d.Permissions.Where(p => p.StartsWith(Permissions.Prefixes.Scope, StringComparison.Ordinal)).Select(p => p[Permissions.Prefixes.Scope.Length..])]);

    private static async Task CheckScopes(IOpenIddictScopeManager scopes, string[] list, bool machine, CancellationToken ct)
    {
        foreach (var s in list)
        {
            if (await scopes.FindByNameAsync(s, ct) is null) throw ApiProblem.Invalid("scopes", $"unknown scope '{new string(s.Where(c => char.IsLetterOrDigit(c) || c is ':' or '-' or '_').Take(60).ToArray())}'");
            if (machine && !s.EndsWith(":read", StringComparison.Ordinal)) throw ApiProblem.Invalid("scopes", "client_credentials clients may only hold :read scopes");
        }
    }

    /// <summary>Machine read on a plaintext-PII system is refused (422) unless Modules__{key}__AllowMachineRead=true.</summary>
    private static void CheckMachineRead(IConfiguration cfg, IEnumerable<ModuleDefinition> modules, string[] grants, string[] scopes)
    {
        if (!grants.Contains(GrantTypes.ClientCredentials)) return;
        if (MachineReadPolicy.Blocked(cfg, scopes, modules).Any())
            throw ApiProblem.Invalid("scopes", "machine read on a system with plaintext personal data is not enabled (Modules__{key}__AllowMachineRead)");
    }

    private static string[]? Warnings(string[] grants, string[] scopes) =>
        grants.Contains(GrantTypes.ClientCredentials) && scopes.Any(s => MachineReadPolicy.IsPiiSystem(s.Split(':', 2)[0]))
            ? ["Machine read on a system that holds plaintext personal data. Confirm this is approved (RA 10173)."] : null;

    private static async Task<ClientDto> ToDto(IOpenIddictApplicationManager apps, object app, string? secret, CancellationToken ct)
    {
        var d = new OpenIddictApplicationDescriptor();
        await apps.PopulateAsync(d, app, ct);
        var (grants, scopes) = Split(d);
        return new ClientDto(d.ClientId!, d.DisplayName, grants, scopes, d.ClientType == ClientTypes.Confidential, !d.Properties.ContainsKey("disabled"), secret, Warnings(grants, scopes));
    }
}
