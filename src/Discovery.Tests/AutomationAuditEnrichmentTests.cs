using System.Text.Json;
using Discovery.Core.Cqrs.AutomationScripts.Commands;
using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Core.Interfaces.Auth;
using Discovery.Core.Interfaces.Identity;
using Discovery.Infrastructure.Cqrs.AutomationScripts;
using Discovery.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Discovery.Tests;

public class AutomationAuditEnrichmentTests
{
    [Test]
    public async Task ScriptService_GetAuditAsync_ResolvesUserFieldsAndKeepsFallback()
    {
        var userId = Guid.NewGuid();
        var missingUserId = Guid.NewGuid();
        var scriptId = Guid.NewGuid();

        var scriptRepo = new InMemoryScriptRepo();
        var auditRepo = new InMemoryScriptAuditRepo();
        auditRepo.Entries.AddRange([
            new AutomationScriptAudit
            {
                Id = Guid.NewGuid(),
                ScriptId = scriptId,
                ChangeType = AutomationScriptChangeType.Updated,
                Reason = "Ajuste de parsing",
                ChangedBy = $"user:{userId}",
                ChangedAt = DateTime.UtcNow
            },
            new AutomationScriptAudit
            {
                Id = Guid.NewGuid(),
                ScriptId = scriptId,
                ChangeType = AutomationScriptChangeType.Created,
                Reason = "created",
                ChangedBy = $"user:{missingUserId}",
                ChangedAt = DateTime.UtcNow.AddMinutes(-5)
            },
            new AutomationScriptAudit
            {
                Id = Guid.NewGuid(),
                ScriptId = scriptId,
                ChangeType = AutomationScriptChangeType.Consumed,
                Reason = "consume-payload",
                ChangedBy = "system",
                ChangedAt = DateTime.UtcNow.AddMinutes(-10)
            }
        ]);

        var userRepo = new InMemoryUserRepo(new User
        {
            Id = userId,
            FullName = "Pedro Stefano",
            Login = "pedrostefano",
            Email = "pedro@empresa.com"
        });

        var svc = new AutomationScriptService(scriptRepo, auditRepo, new NoOpLoggingService(), userRepo);

        var result = await svc.GetAuditAsync(scriptId);

        Assert.That(result, Has.Count.EqualTo(3));
        Assert.That(userRepo.BatchCalls, Is.EqualTo(1));

        Assert.That(result[0].ChangedBy, Is.EqualTo($"user:{userId}"));
        Assert.That(result[0].ChangedByName, Is.EqualTo("Pedro Stefano"));
        Assert.That(result[0].ChangedByLogin, Is.EqualTo("pedrostefano"));
        Assert.That(result[0].ChangedByEmail, Is.EqualTo("pedro@empresa.com"));

        Assert.That(result[1].ChangedBy, Is.EqualTo($"user:{missingUserId}"));
        Assert.That(result[1].ChangedByName, Is.Null);
        Assert.That(result[1].ChangedByLogin, Is.Null);
        Assert.That(result[1].ChangedByEmail, Is.Null);

        Assert.That(result[2].ChangedBy, Is.EqualTo("system"));
        Assert.That(result[2].ChangedByName, Is.Null);
    }

    [Test]
    public async Task ScriptService_UpdateAsync_RequiresReason_AndRecordsContentInSnapshots()
    {
        var scriptRepo = new InMemoryScriptRepo();
        var auditRepo = new InMemoryScriptAuditRepo();
        var svc = new AutomationScriptService(scriptRepo, auditRepo, new NoOpLoggingService());

        var created = await svc.CreateAsync(new CreateAutomationScriptRequest
        {
            Name = "AnyDesk_ID",
            Summary = "Coleta ID",
            ScriptType = AutomationScriptType.PowerShell,
            Version = "1.0.0",
            Content = "Write-Output 'v1'",
            IsActive = true
        }, "user:11111111-1111-1111-1111-111111111111", "127.0.0.1", "corr-1");

        Assert.That(auditRepo.Entries, Has.Count.EqualTo(1));
        using (var createdDoc = JsonDocument.Parse(auditRepo.Entries[0].NewValueJson!))
        {
            Assert.That(createdDoc.RootElement.GetProperty("content").GetString(), Is.EqualTo("Write-Output 'v1'"));
        }

        Assert.That(
            () => svc.UpdateAsync(created.Id, new UpdateAutomationScriptRequest
            {
                Name = "AnyDesk_ID",
                Summary = "Coleta ID",
                ScriptType = AutomationScriptType.PowerShell,
                Version = "1.0.1",
                Content = "Write-Output 'v2'",
                IsActive = true,
                Reason = "   "
            }, "user:11111111-1111-1111-1111-111111111111", "127.0.0.1", "corr-2"),
            Throws.TypeOf<InvalidOperationException>());

        await svc.UpdateAsync(created.Id, new UpdateAutomationScriptRequest
        {
            Name = "AnyDesk_ID",
            Summary = "Coleta ID",
            ScriptType = AutomationScriptType.PowerShell,
            Version = "1.0.1",
            Content = "Write-Output 'v2'",
            IsActive = true,
            Reason = "  Corrigido retorno  "
        }, "user:11111111-1111-1111-1111-111111111111", "127.0.0.1", "corr-3");

        Assert.That(auditRepo.Entries, Has.Count.EqualTo(2));
        var updateAudit = auditRepo.Entries[1];
        Assert.That(updateAudit.Reason, Is.EqualTo("Corrigido retorno"));

        using var oldDoc = JsonDocument.Parse(updateAudit.OldValueJson!);
        using var newDoc = JsonDocument.Parse(updateAudit.NewValueJson!);
        Assert.That(oldDoc.RootElement.GetProperty("content").GetString(), Is.EqualTo("Write-Output 'v1'"));
        Assert.That(newDoc.RootElement.GetProperty("content").GetString(), Is.EqualTo("Write-Output 'v2'"));
    }

    [Test]
    public async Task UpdateCommandHandler_EmptyReason_ReturnsReasonValidationError()
    {
        var scriptRepo = new InMemoryScriptRepo();
        var auditRepo = new InMemoryScriptAuditRepo();
        var svc = new AutomationScriptService(scriptRepo, auditRepo, new NoOpLoggingService());

        var created = await svc.CreateAsync(new CreateAutomationScriptRequest
        {
            Name = "AnyDesk_ID",
            Summary = "Coleta ID",
            ScriptType = AutomationScriptType.PowerShell,
            Version = "1.0.0",
            Content = "Write-Output 'v1'",
            IsActive = true
        }, "user:11111111-1111-1111-1111-111111111111", "127.0.0.1", "corr-1");

        var handler = new UpdateAutomationScriptCommandHandler(svc);
        var result = await handler.Handle(new UpdateAutomationScriptCommand(
            Id: created.Id,
            Name: "AnyDesk_ID",
            Summary: "Coleta ID",
            ScriptType: AutomationScriptType.PowerShell,
            Version: "1.0.1",
            Content: "Write-Output 'v2'",
            IsActive: true,
            Reason: ""), CancellationToken.None);

        Assert.That(result.IsFailure, Is.True);
        Assert.That(result.Errors[0].Code, Is.EqualTo("Validation"));
        Assert.That(result.Errors[0].Field, Is.EqualTo("reason"));
    }

    [Test]
    public async Task TaskService_GetAuditAsync_ResolvesUserFields()
    {
        var userId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var auditRepo = new InMemoryTaskAuditRepo();
        auditRepo.Entries.Add(new AutomationTaskAudit
        {
            Id = Guid.NewGuid(),
            TaskId = taskId,
            ChangeType = AutomationTaskChangeType.Updated,
            Reason = "Agendamento ajustado",
            ChangedBy = $"user:{userId}",
            ChangedAt = DateTime.UtcNow
        });

        var userRepo = new InMemoryUserRepo(new User
        {
            Id = userId,
            FullName = "Ana Silva",
            Login = "ana.silva",
            Email = "ana@empresa.com"
        });

        var services = new ServiceCollection().BuildServiceProvider();
        var svc = new AutomationTaskService(
            null!,
            auditRepo,
            null!,
            null!,
            null!,
            null!,
            null!,
            new NoOpLoggingService(),
            null!,
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AutomationTaskService>.Instance,
            userRepo);

        var result = await svc.GetAuditAsync(taskId);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].ChangedByName, Is.EqualTo("Ana Silva"));
        Assert.That(result[0].ChangedByLogin, Is.EqualTo("ana.silva"));
        Assert.That(result[0].ChangedByEmail, Is.EqualTo("ana@empresa.com"));
    }

    private sealed class InMemoryScriptRepo : IAutomationScriptRepository
    {
        private readonly Dictionary<Guid, AutomationScriptDefinition> _items = new();

        public Task<AutomationScriptDefinition> CreateAsync(AutomationScriptDefinition script)
        {
            if (script.Id == Guid.Empty) script.Id = Guid.NewGuid();
            script.CreatedAt = DateTime.UtcNow;
            script.UpdatedAt = DateTime.UtcNow;
            script.LastUpdatedAt = DateTime.UtcNow;
            _items[script.Id] = script;
            return Task.FromResult(script);
        }

        public Task<AutomationScriptDefinition?> GetByIdAsync(Guid id, bool includeInactive = false)
            => Task.FromResult(_items.TryGetValue(id, out var s) && (includeInactive || s.IsActive) ? s : null);

        public Task<AutomationScriptDefinition?> GetByIdIncludingDeletedAsync(Guid id)
            => Task.FromResult(_items.TryGetValue(id, out var s) ? s : null);

        public Task<IReadOnlyDictionary<Guid, string>> GetNamesByIdsAsync(IReadOnlyCollection<Guid> ids)
            => Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());

        public Task<IReadOnlyDictionary<Guid, AutomationScriptDefinition>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, bool includeInactive = false)
            => Task.FromResult<IReadOnlyDictionary<Guid, AutomationScriptDefinition>>(new Dictionary<Guid, AutomationScriptDefinition>());

        public Task<IReadOnlyList<AutomationScriptDefinition>> GetListPageAsync(Guid? clientId, bool activeOnly, string? cursor, int limit, string? search = null, AutomationScriptType? scriptType = null, UserScopeAccess? scopeAccess = null)
            => Task.FromResult<IReadOnlyList<AutomationScriptDefinition>>([]);

        public Task<int> CountAsync(Guid? clientId, bool activeOnly, string? search = null, AutomationScriptType? scriptType = null, UserScopeAccess? scopeAccess = null)
            => Task.FromResult(0);

        public Task UpdateAsync(AutomationScriptDefinition script)
        {
            script.UpdatedAt = DateTime.UtcNow;
            script.LastUpdatedAt = DateTime.UtcNow;
            _items[script.Id] = script;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid id)
        {
            _items.Remove(id);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryScriptAuditRepo : IAutomationScriptAuditRepository
    {
        public List<AutomationScriptAudit> Entries { get; } = [];

        public Task CreateAsync(AutomationScriptAudit audit)
        {
            if (audit.Id == Guid.Empty) audit.Id = Guid.NewGuid();
            audit.ChangedAt = DateTime.UtcNow;
            Entries.Add(audit);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AutomationScriptAudit>> GetByScriptIdAsync(Guid scriptId, int limit = 100)
            => Task.FromResult<IReadOnlyList<AutomationScriptAudit>>(
                Entries.Where(x => x.ScriptId == scriptId).OrderByDescending(x => x.ChangedAt).Take(limit).ToList());
    }

    private sealed class InMemoryTaskAuditRepo : IAutomationTaskAuditRepository
    {
        public List<AutomationTaskAudit> Entries { get; } = [];

        public Task CreateAsync(AutomationTaskAudit audit)
        {
            Entries.Add(audit);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AutomationTaskAudit>> GetByTaskIdAsync(Guid taskId, int limit = 100)
            => Task.FromResult<IReadOnlyList<AutomationTaskAudit>>(
                Entries.Where(x => x.TaskId == taskId).OrderByDescending(x => x.ChangedAt).Take(limit).ToList());
    }

    private sealed class InMemoryUserRepo(params User[] users) : IUserRepository
    {
        private readonly Dictionary<Guid, User> _users = users.ToDictionary(u => u.Id);
        public int BatchCalls { get; private set; }

        public Task<IReadOnlyList<User>> GetByIdsAsync(IEnumerable<Guid> ids)
        {
            BatchCalls++;
            var list = ids.Where(_users.ContainsKey).Select(id => _users[id]).ToList();
            return Task.FromResult<IReadOnlyList<User>>(list);
        }

        public Task<User?> GetByIdAsync(Guid id) => Task.FromResult(_users.GetValueOrDefault(id));
        public Task<User?> GetByLoginAsync(string login) => Task.FromResult<User?>(null);
        public Task<User?> GetByEmailAsync(string email) => Task.FromResult<User?>(null);
        public Task<User?> GetByLoginOrEmailAsync(string loginOrEmail) => Task.FromResult<User?>(null);
        public Task<IReadOnlyList<User>> GetAllPageAsync(string? cursor, int take = 50) => Task.FromResult<IReadOnlyList<User>>([]);
        public Task<User> CreateAsync(User user) => Task.FromResult(user);
        public Task<User> UpdateAsync(User user) => Task.FromResult(user);
        public Task<bool> SetMfaConfiguredAsync(Guid userId, bool configured) => Task.FromResult(true);
        public Task<bool> SetLastLoginAsync(Guid userId, DateTime at) => Task.FromResult(true);
        public Task<bool> SetMfaFailureStateAsync(Guid userId, int failedAttempts, DateTime? lockoutUntil) => Task.FromResult(true);
        public Task<bool> ResetMfaFailureStateAsync(Guid userId) => Task.FromResult(true);
        public Task<bool> ExistsByLoginAsync(string login) => Task.FromResult(false);
        public Task<bool> ExistsByEmailAsync(string email) => Task.FromResult(false);
        public Task<int> CountAsync() => Task.FromResult(_users.Count);
    }

    private sealed class NoOpLoggingService : ILoggingService
    {
        public Task LogAsync(Discovery.Core.Enums.LogLevel level, LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogInfoAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogDebugAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogWarningAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogErrorAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogFatalAsync(LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogExceptionAsync(Exception exception, LogType type, LogSource source, string message, object? dataJson = null, string? agentId = null, string? siteId = null, string? clientId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
