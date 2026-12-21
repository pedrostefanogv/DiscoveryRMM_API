using System.Reflection;
using System.Text.Json;
using Discovery.Api.Controllers;
using Discovery.Api.Filters;
using Discovery.Core.Entities.Identity;
using Discovery.Core.Enums.Identity;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Discovery.Tests;

/// <summary>Contrato RBAC dedicado do chat (SupportChat.View/Edit) e diretório de candidatos.</summary>
[TestFixture]
public class SupportChatRbacTests
{
    [Test]
    public void Chat_controllers_declaram_somente_SupportChat_nos_endpoints_do_atendente()
    {
        var controllers = new[]
        {
            typeof(SupportChatController),
            typeof(TicketChatController),
            typeof(SupportChatParticipantsController),
            typeof(SupportCallController)
        };
        var resourceField = typeof(RequirePermissionAttribute).GetField("_resource", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var actionField = typeof(RequirePermissionAttribute).GetField("_action", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var scopeField = typeof(RequirePermissionAttribute).GetField("_scopeSource", BindingFlags.NonPublic | BindingFlags.Instance)!;

        foreach (var controller in controllers)
        {
            var actions = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>(inherit: false).Any()).ToList();
            Assert.That(actions, Is.Not.Empty, controller.Name);
            foreach (var action in actions)
            {
                var attrs = action.GetCustomAttributes<RequirePermissionAttribute>(inherit: false).ToList();
                Assert.That(attrs, Has.Count.EqualTo(1), $"{controller.Name}.{action.Name} deve ter exatamente um RequirePermission");
                var resource = (ResourceType)resourceField.GetValue(attrs[0])!;
                var actionType = (ActionType)actionField.GetValue(attrs[0])!;
                var scope = (ScopeSource)scopeField.GetValue(attrs[0])!;
                Assert.That(resource, Is.EqualTo(ResourceType.SupportChat), $"{controller.Name}.{action.Name}");
                Assert.That(actionType, Is.AnyOf(ActionType.View, ActionType.Edit), $"{controller.Name}.{action.Name}");
                Assert.That(scope, Is.EqualTo(ScopeSource.AccessList), $"{controller.Name}.{action.Name}");
            }
        }

        var candidate = typeof(SupportChatParticipantsController).GetMethod(nameof(SupportChatParticipantsController.CollaboratorCandidates))!;
        var candidateAttr = candidate.GetCustomAttribute<RequirePermissionAttribute>()!;
        Assert.That((ResourceType)resourceField.GetValue(candidateAttr)!, Is.EqualTo(ResourceType.SupportChat));
        Assert.That((ActionType)actionField.GetValue(candidateAttr)!, Is.EqualTo(ActionType.Edit));
        Assert.That((ScopeSource)scopeField.GetValue(candidateAttr)!, Is.EqualTo(ScopeSource.AccessList));
    }

    [Test]
    public void SupportChat_resource_existe_e_nao_mistra_acoes_em_Tickets()
    {
        Assert.That(Enum.GetValues<ResourceType>(), Does.Contain(ResourceType.SupportChat));
        var ticketsAction = typeof(TicketsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<RequirePermissionAttribute>(inherit: false))
            .Any(a => (ResourceType)typeof(RequirePermissionAttribute).GetField("_resource", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(a)! == ResourceType.Tickets);
        Assert.That(ticketsAction, Is.True, "ações fora do chat continuam em Tickets");
    }

    [Test]
    public void Agent_start_e_rota_POST_start_autenticada_pelo_middleware_do_agent_sem_SupportChat()
    {
        Assert.That(typeof(AgentSupportCallController).GetCustomAttribute<AllowAnonymousAttribute>(), Is.Not.Null);
        var method = typeof(AgentSupportCallController).GetMethod(nameof(AgentSupportCallController.Start))!;
        Assert.That(method.GetCustomAttribute<HttpPostAttribute>()?.Template, Is.EqualTo("start"));
        Assert.That(method.GetCustomAttributes<RequirePermissionAttribute>(inherit: false), Is.Empty);
    }

    [Test]
    public async Task Candidates_are_active_users_with_SupportChatEdit_in_the_chat_scope_and_no_secrets()
    {
        var options = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"support-chat-candidates-{Guid.NewGuid():N}").Options;
        await using var db = new CandidateTestDb(options);
        var clientId = Guid.NewGuid(); var siteId = Guid.NewGuid(); var otherSite = Guid.NewGuid(); var otherClient = Guid.NewGuid();
        var edit = new Permission { Id = Guid.NewGuid(), ResourceType = ResourceType.SupportChat, ActionType = ActionType.Edit };
        var view = new Permission { Id = Guid.NewGuid(), ResourceType = ResourceType.SupportChat, ActionType = ActionType.View };
        db.Permissions.AddRange(edit, view);

        var requester = AddUser(db, "aaa-requester", "aaa@example.test", "AAA Requester");
        var global = AddUser(db, "global-login", "global@example.test", "Global Edit");
        var client = AddUser(db, "client-login", "client@example.test", "Client Edit");
        var site = AddUser(db, "site-login", "site@example.test", "Site Edit");
        var otherSiteUser = AddUser(db, "other-site-login", "other-site@example.test", "Outro Site Edit");
        var otherClientUser = AddUser(db, "other-client-login", "other-client@example.test", "Outro Cliente Edit");
        var viewOnly = AddUser(db, "view-only-login", "view-only@example.test", "View Only");
        var inactiveUser = AddUser(db, "inactive-login", "inactive@example.test", "Inactive Edit", active: false);
        var inactiveGroupUser = AddUser(db, "inactive-group-login", "inactive-group@example.test", "Inactive Group Edit");
        var inactiveRoleUser = AddUser(db, "inactive-role-login", "inactive-role@example.test", "Inactive Role Edit");
        var noPermission = AddUser(db, "no-permission-login", "no-permission@example.test", "No Permission Edit");

        Grant(db, requester, edit, ScopeLevel.Global);
        Grant(db, global, edit, ScopeLevel.Global);
        Grant(db, client, edit, ScopeLevel.Client, clientId);
        Grant(db, site, edit, ScopeLevel.Site, siteId);
        Grant(db, otherSiteUser, edit, ScopeLevel.Site, otherSite);
        Grant(db, otherClientUser, edit, ScopeLevel.Client, otherClient);
        Grant(db, viewOnly, view, ScopeLevel.Global);
        Grant(db, inactiveUser, edit, ScopeLevel.Global);
        Grant(db, inactiveGroupUser, edit, ScopeLevel.Global, groupIsActive: false);
        Grant(db, inactiveRoleUser, edit, ScopeLevel.Global, roleIsActive: false);
        await db.SaveChangesAsync();

        var directory = new SupportChatCandidateDirectory(db);
        var found = await directory.FindEligibleAsync(clientId, siteId, query: null, limit: 50, excludeUserId: requester);
        Assert.That(found.Select(x => x.Id), Is.EquivalentTo(new[] { global, client, site }));
        Assert.That(found.Select(x => x.Id), Does.Not.Contain(inactiveUser));
        Assert.That(found.Select(x => x.Id), Does.Not.Contain(inactiveGroupUser));
        Assert.That(found.Select(x => x.Id), Does.Not.Contain(inactiveRoleUser));
        Assert.That(found.Select(x => x.Id), Does.Not.Contain(viewOnly));
        Assert.That(found.Select(x => x.Id), Does.Not.Contain(noPermission));

        var properties = typeof(Discovery.Core.Cqrs.Tickets.Chat.Dtos.SupportChatCandidateDto).GetProperties().Select(p => p.Name).OrderBy(n => n).ToArray();
        Assert.That(properties, Is.EqualTo(new[] { "DisplayName", "Email", "Id", "Username" }));
        var json = JsonSerializer.Serialize(found);
        Assert.That(json, Does.Not.Contain("segredo-de-senha"));
        Assert.That(json, Does.Not.Contain("PasswordHash"));
        Assert.That(json, Does.Not.Contain("PasswordSalt"));

        var byName = await directory.FindEligibleAsync(clientId, siteId, "GLOBAL EDIT", 50, requester);
        Assert.That(byName.Select(x => x.Id), Is.EqualTo(new[] { global }));
        var byLogin = await directory.FindEligibleAsync(clientId, siteId, "client-login", 50, requester);
        Assert.That(byLogin.Select(x => x.Id), Is.EqualTo(new[] { client }));
        var byEmail = await directory.FindEligibleAsync(clientId, siteId, "site@example.test", 50, requester);
        Assert.That(byEmail.Select(x => x.Id), Is.EqualTo(new[] { site }));
        var limited = await directory.FindEligibleAsync(clientId, siteId, "edit", 2, requester);
        Assert.That(limited, Has.Count.EqualTo(2));
        var requesterResult = await directory.FindEligibleAsync(clientId, siteId, "aaa-requester", 50, excludeUserId: null);
        Assert.That(requesterResult.Select(x => x.Id), Is.EqualTo(new[] { requester }));
    }

    private static Guid AddUser(DiscoveryDbContext db, string login, string email, string fullName, bool active = true)
    {
        var user = new User
        {
            Id = Guid.NewGuid(), Login = login, Email = email, FullName = fullName, IsActive = active,
            PasswordHash = "segredo-de-senha", PasswordSalt = "segredo-de-salt",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        db.Users.Add(user);
        return user.Id;
    }

    private static void Grant(DiscoveryDbContext db, Guid userId, Permission permission, ScopeLevel scope, Guid? scopeId = null,
        bool groupIsActive = true, bool roleIsActive = true)
    {
        var group = new UserGroup { Id = Guid.NewGuid(), Name = $"g-{Guid.NewGuid():N}", IsActive = groupIsActive, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var role = new Role { Id = Guid.NewGuid(), Name = $"r-{Guid.NewGuid():N}", IsActive = roleIsActive, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.UserGroups.Add(group); db.Roles.Add(role);
        db.UserGroupMemberships.Add(new UserGroupMembership { UserId = userId, GroupId = group.Id, JoinedAt = DateTime.UtcNow });
        db.UserGroupRoles.Add(new UserGroupRole { Id = Guid.NewGuid(), GroupId = group.Id, RoleId = role.Id, ScopeLevel = scope, ScopeId = scopeId, AssignedAt = DateTime.UtcNow });
        db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = permission.Id });
    }

    /// <summary>Só as tabelas de identidade/RBAC: evita o embedding vetorial (Postgres) no InMemory.</summary>
    private sealed class CandidateTestDb(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var allowed = new HashSet<Type>
            {
                typeof(User), typeof(UserGroup), typeof(UserGroupMembership), typeof(Role),
                typeof(Permission), typeof(RolePermission), typeof(UserGroupRole)
            };
            foreach (var type in typeof(User).Assembly.GetTypes().Where(t =>
                         t.IsClass && t.Namespace?.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal) == true
                         && !allowed.Contains(t)))
                modelBuilder.Ignore(type);
            modelBuilder.Entity<User>().HasKey(x => x.Id);
            modelBuilder.Entity<UserGroup>().HasKey(x => x.Id);
            modelBuilder.Entity<UserGroupMembership>().HasKey(x => new { x.UserId, x.GroupId });
            modelBuilder.Entity<Role>().HasKey(x => x.Id);
            modelBuilder.Entity<Permission>().HasKey(x => x.Id);
            modelBuilder.Entity<RolePermission>().HasKey(x => new { x.RoleId, x.PermissionId });
            modelBuilder.Entity<UserGroupRole>().HasKey(x => x.Id);
        }
    }
}
