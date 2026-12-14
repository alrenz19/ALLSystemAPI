using MySql.Data.MySqlClient;
using Polly;
using Polly.CircuitBreaker;

namespace APICenter.Modules.Kit;

public enum MySqlFailureKind { Other, Unavailable, LockConflict, Duplicate }

public static class MySqlFailures
{
    // connection refused / lost / too many connections / access problems / server shutdown
    private static readonly HashSet<int> Down = [1040, 1042, 1043, 1045, 1129, 1130, 1053, 1152, 1153, 1158, 1159, 1160, 1161, 1927, 2002, 2003, 2005, 2006, 2013];

    public static MySqlFailureKind Classify(int number) => number switch
    {
        1205 or 1213 => MySqlFailureKind.LockConflict,
        1062 => MySqlFailureKind.Duplicate,
        _ when Down.Contains(number) => MySqlFailureKind.Unavailable,
        _ => MySqlFailureKind.Other,
    };

    /// <summary>MySQL error number found anywhere in the exception chain, or null.</summary>
    public static int? Number(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is MySqlException m) return m.Number;
        return null;
    }

    public static bool IsTimeoutOrNetwork(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is TimeoutException or System.Net.Sockets.SocketException or IOException) return true;
        return false;
    }

    /// <summary>Counts toward the breaker: DB unreachable or timed out.</summary>
    public static bool IsTransient(Exception e) =>
        e is not ApiProblem && (Number(e) is { } n ? Classify(n) == MySqlFailureKind.Unavailable : IsTimeoutOrNetwork(e));

    public static bool IsLockConflict(Exception e) => Number(e) is { } n && Classify(n) == MySqlFailureKind.LockConflict;
    public static bool IsDuplicate(Exception e) => Number(e) is { } n && Classify(n) == MySqlFailureKind.Duplicate;
}

/// <summary>One circuit breaker per module: 50% failures over 30 s, at least 10 calls, open 30 s.</summary>
public sealed class ModuleResilience
{
    private readonly CircuitBreakerStateProvider _state = new();
    public ResiliencePipeline Pipeline { get; }
    public string Code { get; }

    public ModuleResilience(string code, TimeProvider? time = null, int minimumThroughput = 10)
    {
        Code = code;
        Pipeline = new ResiliencePipelineBuilder { TimeProvider = time ?? TimeProvider.System }
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = 0.5,
                SamplingDuration = TimeSpan.FromSeconds(30),
                MinimumThroughput = minimumThroughput,
                BreakDuration = TimeSpan.FromSeconds(30),
                ShouldHandle = new PredicateBuilder().Handle<Exception>(MySqlFailures.IsTransient),
                StateProvider = _state,
            }).Build();
    }

    public string BreakerState => _state.CircuitState.ToString();

    /// <summary>Runs the call through the breaker. Open breaker or a DB outage becomes 503; other errors pass through.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, ValueTask<T>> call, CancellationToken ct)
    {
        try { return await Pipeline.ExecuteAsync(call, ct); }
        catch (BrokenCircuitException) { throw ApiProblem.Unavailable(); }
        catch (Exception e) when (MySqlFailures.IsTransient(e)) { throw ApiProblem.Unavailable(); }
    }
}

/// <summary>Registry so the health endpoint can list every module breaker.</summary>
public sealed class ModuleResilienceRegistry
{
    private readonly Dictionary<string, ModuleResilience> _byCode = [];
    public ModuleResilience For(string code)
    {
        lock (_byCode) return _byCode.TryGetValue(code, out var r) ? r : _byCode[code] = new ModuleResilience(code);
    }
    public IReadOnlyCollection<ModuleResilience> All { get { lock (_byCode) return [.. _byCode.Values]; } }
}
