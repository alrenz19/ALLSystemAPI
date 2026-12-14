using System.Data;
using System.Data.Common;
using APICenter.Api.Auth;
using APICenter.Identity;
using APICenter.Modules.Kit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace APICenter.Tests.Unit;

/// <summary>Regression tests for wave1-step7b (security re-audit) findings: wave1-fix3. DB paths are in Wave1Fix3IntegrationTests.</summary>
public class Wave1Fix3Tests
{
    // 2. MED: the beneficiary of a request cannot be its second approver
    [Fact] // fails before the fix: CanDecide only compared the decider with the requester
    public void Approval_TargetUserCannotDecide_ReasonBeneficiary()
    {
        Guid requester = Guid.NewGuid(), target = Guid.NewGuid();
        Assert.Equal("beneficiary", AdminApprovalRules.DenyReason(requester, target, target));
        Assert.False(AdminApprovalRules.CanDecide(requester, target, target));
        Assert.Equal("same_admin", AdminApprovalRules.DenyReason(requester, target, requester));
        Assert.Null(AdminApprovalRules.DenyReason(requester, target, Guid.NewGuid()));
        Assert.Null(AdminApprovalRules.DenyReason(requester, null, Guid.NewGuid())); // client changes have no target
    }

    // 6. LOW: the last active admin
    [Fact]
    public void LastActiveAdmin_CanNeverBeDisabled()
    {
        Assert.False(AdminApprovalRules.MayDisableAdmin(0));
        Assert.True(AdminApprovalRules.MayDisableAdmin(1));
    }

    // carry-over: {system}:write per user (D4)
    [Fact] // fails before the fix: :write was governed by the client only, any user of the client could write
    public void WriteScope_NeedsAUserScopeGrant_LikeRead()
    {
        HashSet<string> none = [], linked = ["hr-labor"];
        Assert.True(ScopeEntitlements.NeedsGrant("hr-labor:write"));
        Assert.Equal(["hr-labor:write"], ScopeEntitlements.Denied(["hr-labor:write"], RoleNames.User, none, linked));
        Assert.Empty(ScopeEntitlements.Denied(["hr-labor:write"], RoleNames.User, new HashSet<string> { "hr-labor:write" }, linked));
    }

    // 7. LOW: innodb_lock_wait_timeout must not stay on the pooled connection
    private sealed class FakeTx(DbConnection c) : DbTransaction
    {
        protected override DbConnection DbConnection => c;
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        public override void Commit() { }
        public override void Rollback() { }
    }

    /// <summary>Provider-neutral command: accepts the fake transaction (the MySQL command insists on its own type).</summary>
    private sealed class FakeCmd : DbCommand
    {
        [System.Diagnostics.CodeAnalysis.AllowNull] public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection { get; } = new Microsoft.Data.SqlClient.SqlCommand().Parameters;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }

    /// <summary>No server: opens, transactions and commands are faked, every command is recorded.</summary>
    private sealed class Recorder : IDbConnectionInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor
    {
        public readonly List<string> Sql = [];
        public InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData e, InterceptionResult<DbCommand> r) =>
            InterceptionResult<DbCommand>.SuppressWithResult(new FakeCmd());
        public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection c, ConnectionEventData e, InterceptionResult r, CancellationToken ct = default) => ValueTask.FromResult(InterceptionResult.Suppress());
        public ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection c, ConnectionEventData e, InterceptionResult r) => ValueTask.FromResult(InterceptionResult.Suppress());
        public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection c, TransactionStartingEventData e, InterceptionResult<DbTransaction> r, CancellationToken ct = default) =>
            ValueTask.FromResult(InterceptionResult<DbTransaction>.SuppressWithResult(new FakeTx(c)));
        public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand cmd, CommandEventData e, InterceptionResult<int> r, CancellationToken ct = default)
        {
            Sql.Add(cmd.CommandText);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
        }
    }

    private sealed class Ctx(DbContextOptions<Ctx> o) : DbContext(o);

    [Fact] // fails before the fix: the SET SESSION was never undone, the next request on that pooled connection waited 5 s for locks
    public async Task ForUpdate_RestoresTheLockWaitTimeout_OnSuccessAndOnError()
    {
        var rec = new Recorder();
        await using var db = new Ctx(new DbContextOptionsBuilder<Ctx>().UseMySQL(W1.FakeCs).AddInterceptors(rec).Options);

        Assert.Equal(1, await Locking.ForUpdateAsync(db, _ => Task.FromResult(1), default));
        Assert.Equal([Locking.SetLockWaitSql, Locking.RestoreLockWaitSql], rec.Sql);

        rec.Sql.Clear();
        await Assert.ThrowsAsync<ApiProblem>(() => Locking.ForUpdateAsync<int>(db, _ => throw ApiProblem.Stale(), default));
        Assert.Equal([Locking.SetLockWaitSql, Locking.RestoreLockWaitSql], rec.Sql);
    }
}
