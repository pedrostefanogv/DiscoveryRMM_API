using System.Collections.Concurrent;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Guard de concorrência para o endpoint interativo de Consulta/BI (/reports/explore).
/// Limita execuções simultâneas globalmente por instância e por usuário, evitando
/// saturação do pool de conexões do PostgreSQL.
/// </summary>
public sealed class ReportExploreConcurrencyGuard
{
    public const int DefaultGlobalMaxConcurrency = 6;
    public const int DefaultPerUserMaxConcurrency = 2;

    private readonly int _perUserMaxConcurrency;
    private readonly SemaphoreSlim _globalSemaphore;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _userSemaphores = new();

    public ReportExploreConcurrencyGuard(
        int globalMaxConcurrency = DefaultGlobalMaxConcurrency,
        int perUserMaxConcurrency = DefaultPerUserMaxConcurrency)
    {
        if (globalMaxConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(globalMaxConcurrency));
        if (perUserMaxConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(perUserMaxConcurrency));

        _globalSemaphore = new SemaphoreSlim(globalMaxConcurrency, globalMaxConcurrency);
        _perUserMaxConcurrency = perUserMaxConcurrency;
    }

    /// <summary>
    /// Tenta adquirir um lease de execução (global + por usuário) sem bloquear indefinidamente.
    /// Retorna <c>false</c> quando o limite global ou do usuário está saturado.
    /// </summary>
    public async Task<(bool Acquired, IDisposable? Lease)> TryAcquireAsync(
        Guid userId,
        TimeSpan waitTimeout = default,
        CancellationToken cancellationToken = default)
    {
        var globalAcquired = await _globalSemaphore.WaitAsync(waitTimeout, cancellationToken);
        if (!globalAcquired)
            return (false, null);

        var userSemaphore = _userSemaphores.GetOrAdd(
            userId,
            _ => new SemaphoreSlim(_perUserMaxConcurrency, _perUserMaxConcurrency));

        bool userAcquired;
        try
        {
            userAcquired = await userSemaphore.WaitAsync(waitTimeout, cancellationToken);
        }
        catch
        {
            _globalSemaphore.Release();
            throw;
        }

        if (!userAcquired)
        {
            _globalSemaphore.Release();
            return (false, null);
        }

        return (true, new LeaseHandle(_globalSemaphore, userSemaphore));
    }

    private sealed class LeaseHandle : IDisposable
    {
        private readonly SemaphoreSlim _global;
        private readonly SemaphoreSlim _user;
        private int _disposed;

        public LeaseHandle(SemaphoreSlim global, SemaphoreSlim user)
        {
            _global = global;
            _user = user;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _user.Release();
            _global.Release();
        }
    }
}
