using APICenter.Modules.Kit;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace APICenter.Tests.Modules.Sample;

// Reference module (test-only). Copy this folder as the pattern for a real module; it follows ARCHITECTURE section 8.
// Real modules are `internal` except {Pascal}Module; the Sample is public so tests can register it.

public sealed class SampleItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int RemainingQuantity { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}

public sealed class SampleRequest
{
    public int Id { get; set; }
    public string Type { get; set; } = "";
    public string Title { get; set; } = "";
    public string RequesterId { get; set; } = "";
    public decimal? Amount { get; set; }
    public string Status { get; set; } = ApprovalStatus.Pending;
    public string? DecidedBy { get; set; }
    public DateTime SubmittedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class SampleDb(DbContextOptions<SampleDb> options) : DbContext(options)
{
    public DbSet<SampleItem> Items => Set<SampleItem>();
    public DbSet<SampleRequest> Requests => Set<SampleRequest>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<SampleItem>(b =>
        {
            b.ToTable("sample_items");
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Name).HasColumnName("name");
            b.Property(x => x.RemainingQuantity).HasColumnName("remaining_quantity");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.Property(x => x.DeletedAt).HasColumnName("deleted_at");
        });
        mb.Entity<SampleRequest>(b =>
        {
            b.ToTable("sample_requests");
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Type).HasColumnName("type");
            b.Property(x => x.Title).HasColumnName("title");
            b.Property(x => x.RequesterId).HasColumnName("requester_id");
            b.Property(x => x.Amount).HasColumnName("amount").HasColumnType("decimal(12,2)");
            b.Property(x => x.Status).HasColumnName("status");
            b.Property(x => x.DecidedBy).HasColumnName("decided_by");
            b.Property(x => x.SubmittedAt).HasColumnName("submitted_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
        LegacyDb.SoftDelete<SampleItem>(mb, i => i.DeletedAt == null);
        LegacyDb.Conventions(mb, TimeZoneInfo.Utc); // UpdatedAt becomes the concurrency token
    }
}

public sealed record ItemDto(int Id, string Name, int RemainingQuantity, string Version);
public sealed record CreateItem(string? Name, int? Quantity);
public sealed record UpdateItem(string? Name, string? Version);
public sealed record ConsumeItem(int? Quantity);

public sealed class CreateItemValidator : AbstractValidator<CreateItem>
{
    public CreateItemValidator() { RuleFor(x => x.Name).NotEmpty().MaximumLength(100); RuleFor(x => x.Quantity).NotNull().GreaterThanOrEqualTo(0); }
}

public sealed class UpdateItemValidator : AbstractValidator<UpdateItem>
{
    public UpdateItemValidator() { RuleFor(x => x.Name).NotEmpty().MaximumLength(100); RuleFor(x => x.Version).NotEmpty(); }
}

public sealed class ConsumeItemValidator : AbstractValidator<ConsumeItem>
{
    public ConsumeItemValidator() => RuleFor(x => x.Quantity).NotNull().GreaterThan(0);
}

public static class SampleModule
{
    public const string Code = "sample";

    public static readonly ModuleDefinition Definition = new(Code, "Sample", AddServices, Map, typeof(SampleApprovalSource), AuditReads: false);

    private static void AddServices(IServiceCollection s, IConfiguration c)
    {
        LegacyDb.Add<SampleDb>(s, c, "Sample");
        s.AddSingleton<IValidator<CreateItem>, CreateItemValidator>();
        s.AddSingleton<IValidator<UpdateItem>, UpdateItemValidator>();
        s.AddSingleton<IValidator<ConsumeItem>, ConsumeItemValidator>();
    }

    private static string Version(SampleItem i) => RowVersion.Compute(i.Id, i.Name, i.RemainingQuantity, i.UpdatedAt, i.DeletedAt);
    private static ItemDto ToDto(SampleItem i) => new(i.Id, i.Name, i.RemainingQuantity, Version(i));

    private static readonly Dictionary<string, System.Linq.Expressions.Expression<Func<SampleItem, object>>> Sorts =
        new() { ["name"] = i => i.Name, ["remainingQuantity"] = i => i.RemainingQuantity };

    private static void Map(RouteGroupBuilder group)
    {
        var items = group.MapResource("items");

        items.MapGet("/", async (HttpContext ctx, SampleDb db, IConfiguration cfg, CancellationToken ct) =>
        {
            var q = ctx.Request.Query;
            var page = PageQuery.Parse(q, RouteKit.MaxPageSize(cfg));
            var query = db.Items.AsNoTracking().AsQueryable();
            if (q["name"].FirstOrDefault() is { Length: > 0 } n) query = query.Where(i => i.Name.Contains(n));
            var ordered = Sorting.Apply(query, q["sort"].FirstOrDefault(), Sorts, i => i.Id);
            var r = await PagedResult<SampleItem>.FromAsync(ordered, page, ct);
            return Results.Ok(new PagedResult<ItemDto>([.. r.Items.Select(ToDto)], r.Page, r.PageSize, r.Total));
        });

        items.MapGet("/{id:int}", async (int id, SampleDb db, CancellationToken ct) =>
            Results.Ok(ToDto(await db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct) ?? throw ApiProblem.NotFound())));

        items.MapPost("/", async (CreateItem body, HttpContext ctx, SampleDb db, CancellationToken ct) =>
        {
            var item = new SampleItem { Name = body.Name!.Trim(), RemainingQuantity = body.Quantity!.Value, UpdatedAt = LegacyTime.NowUtc() };
            db.Items.Add(item);
            await db.SaveChangesAsync(ct);
            ctx.Audit(item.Id.ToString(), ["name", "remainingQuantity"]);
            return Results.Created($"/api/v1/{Code}/items/{item.Id}", ToDto(item));
        }).WithValidation<CreateItem>();

        items.MapMethods("/{id:int}", ["PATCH"], async (int id, UpdateItem body, HttpContext ctx, SampleDb db, CancellationToken ct) =>
        {
            var item = await db.Items.FirstOrDefaultAsync(i => i.Id == id, ct) ?? throw ApiProblem.NotFound();
            RowVersion.Check(Version(item), body.Version);                 // stale client: 409
            item.Name = body.Name!.Trim();
            item.UpdatedAt = LegacyTime.NowUtc();                              // concurrency token: a race between load and save also gives 409
            await db.SaveChangesAsync(ct);
            ctx.Audit(id.ToString(), ["name"]);
            return Results.Ok(ToDto(item));
        }).WithValidation<UpdateItem>();

        items.MapDelete("/{id:int}", async (int id, string? version, HttpContext ctx, SampleDb db, CancellationToken ct) =>
        {
            var item = await db.Items.FirstOrDefaultAsync(i => i.Id == id, ct) ?? throw ApiProblem.NotFound();
            RowVersion.Check(Version(item), version);
            item.DeletedAt = LegacyTime.NowUtc(); item.UpdatedAt = item.DeletedAt.Value;  // soft delete only
            await db.SaveChangesAsync(ct);
            ctx.Audit(id.ToString(), ["deletedAt"]);
            return Results.NoContent();
        });

        // limited quantity: pessimistic lock in a short transaction
        items.MapPost("/{id:int}/consume", async (int id, ConsumeItem body, HttpContext ctx, SampleDb db, CancellationToken ct) =>
        {
            var n = body.Quantity!.Value;
            var dto = await Locking.ForUpdateAsync(db, async t =>
            {
                var row = (await Locking.RowsAsync(db.Items, $"SELECT * FROM sample_items WHERE id = {id} AND deleted_at IS NULL FOR UPDATE", t)).SingleOrDefault()
                    ?? throw ApiProblem.NotFound();
                if (row.RemainingQuantity - n < 0) throw new ApiProblem(409, ProblemCodes.InsufficientQuantity);
                row.RemainingQuantity -= n;
                row.UpdatedAt = LegacyTime.NowUtc();
                await db.SaveChangesAsync(t);
                return ToDto(row);
            }, ct);
            ctx.Audit(id.ToString(), ["remainingQuantity"]);
            return Results.Ok(dto);
        }).WithValidation<ConsumeItem>();
    }
}

public sealed class SampleApprovalSource(SampleDb db) : IApprovalSource
{
    public string SystemCode => SampleModule.Code;
    public IReadOnlyList<string> ApprovalTypes { get; } = ["leave", "expense"];

    private ApprovalItem ToItem(SampleRequest r) => new(SystemCode, r.Id.ToString(), r.Type, r.Title, r.RequesterId, null, r.SubmittedAt, r.Status, r.Amount,
        RowVersion.Compute(r.Id, r.Type, r.Title, r.RequesterId, r.Amount, r.Status, r.DecidedBy, r.UpdatedAt), "");

    public async Task<PagedResult<ApprovalItem>> ListPendingAsync(ApprovalQuery q, CancellationToken ct)
    {
        var rows = db.Requests.AsNoTracking().Where(r => r.Status == ApprovalStatus.Pending);
        if (q.Types is { } types) rows = rows.Where(r => types.Contains(r.Type));
        var ordered = rows.OrderByDescending(r => r.SubmittedAt).ThenByDescending(r => r.Id);
        var list = await ordered.Skip(q.Skip).Take(q.Take).ToListAsync(ct);
        return new PagedResult<ApprovalItem>([.. list.Select(ToItem)], 1, q.Take, await ordered.LongCountAsync(ct));
    }

    public async Task<ApprovalItem?> GetAsync(string id, string? legacyUserId, IReadOnlyList<string>? types, CancellationToken ct) =>
        int.TryParse(id, out var n) && await db.Requests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == n, ct) is { } r && (types is null || types.Contains(r.Type)) ? ToItem(r) : null;

    public async Task<ApprovalItem> DecideAsync(string id, ApprovalDecision d, CallerContext caller, CancellationToken ct)
    {
        if (!int.TryParse(id, out var n)) throw ApiProblem.NotFound();
        return await Locking.ForUpdateAsync(db, async t =>
        {
            var row = (await Locking.RowsAsync(db.Requests, $"SELECT * FROM sample_requests WHERE id = {n} FOR UPDATE", t)).SingleOrDefault()
                ?? throw ApiProblem.NotFound();
            ApprovalRules.Check(ToItem(row), caller, d);   // pending, version, right, not self: re-read under the lock
            row.Status = d.Approve ? ApprovalStatus.Approved : ApprovalStatus.Rejected;
            row.DecidedBy = caller.LegacyUserId;
            row.UpdatedAt = LegacyTime.NowUtc();
            await db.SaveChangesAsync(t);
            return ToItem(row);
        }, ct);
    }
}
