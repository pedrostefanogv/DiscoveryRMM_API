using Discovery.Core.DTOs;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Helpers;
using Discovery.Core.Interfaces;
using System.Net;
using Discovery.Api.DependencyInjection;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Data;
using Discovery.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace Discovery.Tests;

[TestFixture]
public class ManagedFilesAndLinksTests
{
    private static DiscoveryDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<DiscoveryDbContext>()
            .UseInMemoryDatabase($"files-test-{Guid.NewGuid():N}")
            .Options;
        return new FilesTestDbContext(opts);
    }

    private sealed class FilesTestDbContext(DbContextOptions<DiscoveryDbContext> options) : DiscoveryDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var keep = new HashSet<Type>
            {
                typeof(ManagedFile),
                typeof(ManagedFileFolder),
                typeof(FileShareLink),
                typeof(FileShareLinkItem),
                typeof(FileUploadLink),
                typeof(FileAccessLog),
                typeof(Attachment),
                typeof(Client),
                typeof(Site),
                typeof(Ticket),
                typeof(Discovery.Core.Entities.Identity.User),
            };

            foreach (var entityType in typeof(ManagedFile).Assembly.GetTypes()
                         .Where(t => t.IsClass && t.Namespace is not null
                             && t.Namespace.StartsWith("Discovery.Core.Entities", StringComparison.Ordinal))
                         .Where(t => !keep.Contains(t)))
            {
                modelBuilder.Ignore(entityType);
            }

            modelBuilder.Entity<ManagedFile>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<ManagedFileFolder>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<FileShareLink>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<FileShareLinkItem>(e =>
            {
                e.HasKey(x => new { x.ShareLinkId, x.ManagedFileId });
                e.HasOne(x => x.ShareLink).WithMany(l => l.Items).HasForeignKey(x => x.ShareLinkId);
                e.HasOne(x => x.ManagedFile).WithMany().HasForeignKey(x => x.ManagedFileId);
            });
            modelBuilder.Entity<FileUploadLink>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<FileAccessLog>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<Attachment>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<Client>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<Site>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<Ticket>(e => e.HasKey(x => x.Id));
            modelBuilder.Entity<Discovery.Core.Entities.Identity.User>(e => e.HasKey(x => x.Id));
        }
    }

    [Test]
    public void FileValidationHelper_SanitizesReservedNamesAndTraversal()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FileValidationHelper.SanitizeFileName("../../evil/CON.txt"), Is.EqualTo("_CON.txt"));
            Assert.That(FileValidationHelper.NormalizeFolderPath("/../a/b/../c"), Is.EqualTo("/a/b/c"));
            Assert.That(FileValidationHelper.NormalizeExtensions(["pdf", ".PNG"]), Is.EqualTo(new[] { ".pdf", ".png" }));
        });

        var (ok1, _) = FileValidationHelper.ValidateFileType("doc.pdf", "application/pdf", [".pdf"], ["application/pdf"]);
        var (ok2, _) = FileValidationHelper.ValidateFileType("script.exe", "application/x-msdownload", [".pdf"], ["application/pdf"]);
        var (ok3, _) = FileValidationHelper.ValidateFileType("foto.png", "image/png", [".png"], ["image/*"]);

        Assert.Multiple(() =>
        {
            Assert.That(ok1, Is.True);
            Assert.That(ok2, Is.False);
            Assert.That(ok3, Is.True);
        });
    }

    [Test]
    public void AwsSigV4Signer_BuildContentDispositionAttachment_FormatsRfc5987()
    {
        var header = AwsSigV4Signer.BuildContentDispositionAttachment("relatório (final).pdf");
        Assert.That(header, Does.StartWith("attachment; filename=\""));
        Assert.That(header, Does.Contain("filename*=UTF-8''"));
        Assert.That(header, Does.Not.Contain("\r"));
        Assert.That(header, Does.Not.Contain("\n"));
    }

    [Test]
    public async Task ManagedFileService_List_FiltersBySourceUploadLinkId()
    {
        await using var db = CreateDb();
        var linkA = Guid.NewGuid();
        var linkB = Guid.NewGuid();

        var dropA1 = MakeFile("drop-A-1", FileScope.Global, null, null, FileVisibility.Private);
        dropA1.Source = FileSource.ClientUploadLink;
        dropA1.SourceUploadLinkId = linkA;
        dropA1.Category = "Recebidos";

        var dropA2 = MakeFile("drop-A-2", FileScope.Global, null, null, FileVisibility.Private);
        dropA2.Source = FileSource.ClientUploadLink;
        dropA2.SourceUploadLinkId = linkA;
        dropA2.Category = "Recebidos";

        var dropB1 = MakeFile("drop-B-1", FileScope.Global, null, null, FileVisibility.Private);
        dropB1.Source = FileSource.ClientUploadLink;
        dropB1.SourceUploadLinkId = linkB;

        var adminUpload = MakeFile("admin-upload", FileScope.Global, null, null, FileVisibility.Private);

        db.ManagedFiles.AddRange(dropA1, dropA2, dropB1, adminUpload);
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);

        var byLink = await service.ListAsync(new ManagedFileFilter(SourceUploadLinkId: linkA));
        Assert.Multiple(() =>
        {
            Assert.That(byLink.TotalCount, Is.EqualTo(2));
            Assert.That(byLink.Items.Select(f => f.Name), Is.EquivalentTo(new[] { "drop-A-1", "drop-A-2" }));
            Assert.That(byLink.Items.All(f => f.SourceUploadLinkId == linkA), Is.True);
        });

        // Sem o parâmetro o comportamento é idêntico ao anterior (compatibilidade).
        var unfiltered = await service.ListAsync(new ManagedFileFilter());
        Assert.That(unfiltered.TotalCount, Is.EqualTo(4));

        // O novo filtro não pode furar o recorte multi-tenant já aplicado aos demais filtros:
        // um arquivo do link linkA pertencente a outro cliente continua fora do resultado.
        var otherClient = Guid.NewGuid();
        var dropFromOtherClient = MakeFile("drop-outro-cliente", FileScope.Client, otherClient, null, FileVisibility.Private);
        dropFromOtherClient.Source = FileSource.ClientUploadLink;
        dropFromOtherClient.SourceUploadLinkId = linkA;
        db.ManagedFiles.Add(dropFromOtherClient);
        await db.SaveChangesAsync();

        var scoped = await service.ListAsync(
            new ManagedFileFilter(SourceUploadLinkId: linkA),
            allowedClientIds: [Guid.NewGuid()],
            allowedSiteIds: []);

        Assert.That(scoped.Items.Select(f => f.Name), Is.EquivalentTo(new[] { "drop-A-1", "drop-A-2" }));
    }

    [Test]
    public async Task ForwardedHeaders_ResolvesRealClientIpBehindCloudflareEdge()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var options = new ForwardedHeadersOptions();
        ForwardedHeadersServiceCollectionExtensions.ApplyDiscoveryForwardedHeaders(options, config);

        Assert.Multiple(() =>
        {
            Assert.That(options.ForwardLimit, Is.Null, "ForwardLimit=1 (default) só olhava a última entrada do XFF (o edge do Cloudflare).");
            Assert.That(options.ForwardedHeaders, Is.EqualTo(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto));
        });

        // peer = nginx (loopback); XFF = "<cliente>, <edge Cloudflare em 172.64.0.0/13>".
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("127.0.0.1");
        ctx.Request.Headers["X-Forwarded-For"] = "203.0.113.7, 172.68.10.5";

        var middleware = new ForwardedHeadersMiddleware(
            _ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options));
        await middleware.Invoke(ctx);

        Assert.That(ctx.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse("203.0.113.7")));
    }

    [Test]
    public async Task ForwardedHeaders_IgnoresForgedEntriesLeftOfTheRealClient()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var options = new ForwardedHeadersOptions();
        ForwardedHeadersServiceCollectionExtensions.ApplyDiscoveryForwardedHeaders(options, config);

        // O cliente mandou "198.51.100.200" no XFF; Cloudflare e nginx apenas anexam o
        // peer real à direita. A varredura da direita para a esquerda tem que parar no
        // IP real (203.0.113.7) e nunca aceitar a entrada forjada mais à esquerda.
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("127.0.0.1");
        ctx.Request.Headers["X-Forwarded-For"] = "198.51.100.200, 203.0.113.7, 172.68.10.5";

        var middleware = new ForwardedHeadersMiddleware(
            _ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options));
        await middleware.Invoke(ctx);

        Assert.That(ctx.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse("203.0.113.7")));
    }

    [Test]
    public void ForwardedHeaders_ConfiguredProxiesAreMergedWithCloudflareDefaults()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:TrustedProxies:0"] = "10.0.0.5",
            ["Security:TrustedProxyNetworks:0"] = "10.10.0.0/16"
        }).Build();

        var options = new ForwardedHeadersOptions();
        ForwardedHeadersServiceCollectionExtensions.ApplyDiscoveryForwardedHeaders(options, config);

        Assert.Multiple(() =>
        {
            Assert.That(options.KnownProxies, Does.Contain(IPAddress.Parse("10.0.0.5")));
            Assert.That(options.KnownProxies, Does.Contain(IPAddress.Parse("127.0.0.1")),
                "os defaults do loopback não podem ser substituídos pela configuração");
            Assert.That(options.KnownIPNetworks.Select(n => n.BaseAddress.ToString()), Does.Contain("172.64.0.0"),
                "os ranges do Cloudflare não podem ser substituídos pela configuração");
            Assert.That(options.KnownIPNetworks.Select(n => n.BaseAddress.ToString()), Does.Contain("10.10.0.0"));
        });
    }

    [Test]
    public async Task ManagedFileService_ListForAgent_AppliesGlobalClientSiteInheritance()
    {
        await using var db = CreateDb();
        var clientA = Guid.NewGuid();
        var siteA1 = Guid.NewGuid();
        var clientB = Guid.NewGuid();
        var siteB1 = Guid.NewGuid();

        db.ManagedFiles.AddRange(
            MakeFile("global-public", FileScope.Global, null, null, FileVisibility.Public),
            MakeFile("global-private", FileScope.Global, null, null, FileVisibility.Private),
            MakeFile("clientA-agent", FileScope.Client, clientA, null, FileVisibility.AgentOnly),
            MakeFile("siteA1-agent", FileScope.Site, clientA, siteA1, FileVisibility.AgentOnly),
            MakeFile("clientB-agent", FileScope.Client, clientB, null, FileVisibility.AgentOnly),
            MakeFile("siteB1-agent", FileScope.Site, clientB, siteB1, FileVisibility.AgentOnly)
        );
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        var list = await service.ListForAgentAsync(clientA, siteA1);

        Assert.That(list.Select(f => f.Name), Is.EquivalentTo(new[] { "global-public", "clientA-agent", "siteA1-agent" }));
    }

    [Test]
    public async Task ManagedFileService_Folders_CreateRenameDeleteAndListPublic()
    {
        await using var db = CreateDb();
        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);

        // Criação com ancestrais automáticos ("/Instaladores/Windows")
        var sub = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "Windows",
            ParentPath: "/Instaladores",
            Description: "Instaladores Windows",
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Public), "admin");

        Assert.That(sub.Path, Is.EqualTo("/Instaladores/Windows"));
        Assert.That(sub.ParentPath, Is.EqualTo("/Instaladores"));

        var rootFolders = await service.ListFoldersAsync("/");
        Assert.That(rootFolders.Select(f => f.Path), Does.Contain("/Instaladores"));

        // Bloqueia duplicata case-insensitive
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
                Name: "windows",
                ParentPath: "/Instaladores",
                Description: null,
                Scope: FileScope.Global,
                ClientId: null,
                SiteId: null,
                Visibility: FileVisibility.Public), "admin"));

        // Arquivo dentro de /Instaladores/Windows + pasta virtual /Drivers (sem registro explícito)
        var fileInSub = MakeFile("agent-msi", FileScope.Global, null, null, FileVisibility.Public);
        fileInSub.FolderPath = "/Instaladores/Windows";
        var fileInVirtual = MakeFile("nic-driver", FileScope.Global, null, null, FileVisibility.Public);
        fileInVirtual.FolderPath = "/Drivers";
        db.ManagedFiles.AddRange(fileInSub, fileInVirtual);
        await db.SaveChangesAsync();

        // Renomear /Instaladores -> /Pacotes propaga para subpasta e arquivo
        var parentFolder = rootFolders.First(f => f.Path == "/Instaladores");
        var renamed = await service.UpdateFolderAsync(parentFolder.Id, new UpdateManagedFileFolderRequest(Name: "Pacotes"));
        Assert.That(renamed.Path, Is.EqualTo("/Pacotes"));

        var reloadedSub = await service.GetFolderByIdAsync(sub.Id);
        var reloadedFile = await service.GetByIdAsync(fileInSub.Id);
        Assert.Multiple(() =>
        {
            Assert.That(reloadedSub?.Path, Is.EqualTo("/Pacotes/Windows"));
            Assert.That(reloadedSub?.ParentPath, Is.EqualTo("/Pacotes"));
            Assert.That(reloadedFile?.FolderPath, Is.EqualTo("/Pacotes/Windows"));
        });

        // ListPublicFilesAsync retorna pastas explícitas + virtuais com contagem correta
        var (pubFiles, _, pubFolders) = await service.ListPublicFilesAsync(null, null);
        Assert.That(pubFiles, Has.Count.EqualTo(2));
        Assert.That(pubFolders.Select(f => f.Path), Is.EquivalentTo(new[] { "/Drivers", "/Pacotes", "/Pacotes/Windows" }));
        Assert.That(pubFolders.First(f => f.Path == "/Pacotes").FileCount, Is.EqualTo(1));

        // Exclusão com moveFilesToParent=false falha se não estiver vazia
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.DeleteFolderAsync(sub.Id, moveFilesToParent: false));

        // Exclusão com moveFilesToParent=true move o arquivo para /Pacotes
        await service.DeleteFolderAsync(sub.Id, moveFilesToParent: true);
        var movedFile = await service.GetByIdAsync(fileInSub.Id);
        Assert.That(movedFile?.FolderPath, Is.EqualTo("/Pacotes"));
    }

    [Test]
    public async Task ManagedFileService_Folders_CaseInsensitiveAndOrphanPublicAncestor()
    {
        await using var db = CreateDb();
        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);

        var drivers = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "Drivers",
            ParentPath: "/",
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Public), "admin");

        // Arquivo com casing diferente não deve duplicar a pasta em ListFoldersAsync
        var fileLower = MakeFile("audio-driver", FileScope.Global, null, null, FileVisibility.Public);
        fileLower.FolderPath = "/drivers";
        db.ManagedFiles.Add(fileLower);
        await db.SaveChangesAsync();

        var rootFolders = await service.ListFoldersAsync("/");
        Assert.That(rootFolders.Count(f => f.Path.Equals("/Drivers", StringComparison.OrdinalIgnoreCase)), Is.EqualTo(1));

        // Filtro por FolderPath é case-insensitive
        var filteredFiles = await service.ListAsync(new ManagedFileFilter(FolderPath: "/DRIVERS"));
        Assert.That(filteredFiles.Items.Select(x => x.Name), Is.EquivalentTo(new[] { "audio-driver" }));

        // Renomear apenas casing ("Drivers" -> "DRIVERS") propaga para o arquivo
        var recased = await service.UpdateFolderAsync(drivers.Id, new UpdateManagedFileFolderRequest(Name: "DRIVERS"));
        Assert.That(recased.Path, Is.EqualTo("/DRIVERS"));
        var reloadedFile = await service.GetByIdAsync(fileLower.Id);
        Assert.That(reloadedFile?.FolderPath, Is.EqualTo("/DRIVERS"));

        // Pasta dentro de pai privado herda visibilidade Private (Opção A) e não aparece em ListPublicFilesAsync
        var privateParent = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "Interno",
            ParentPath: "/",
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Private), "admin");
        var inheritedPrivateSub = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "Manuais",
            ParentPath: privateParent.Path,
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Public), "admin");

        Assert.That(inheritedPrivateSub.Visibility, Is.EqualTo(FileVisibility.Private));
        var (_, _, pubFolders) = await service.ListPublicFilesAsync(null, null);
        Assert.That(pubFolders.Select(f => f.Path), Does.Not.Contain("/Interno"));
        Assert.That(pubFolders.Select(f => f.Path), Does.Not.Contain("/Interno/Manuais"));
    }

    [Test]
    public async Task ManagedFileService_Folders_OptionA_StrictInheritanceCascadeAndFileDropBlock()
    {
        await using var db = CreateDb();
        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(new InMemoryStubStorage()), config, NullLogger<FileLinkService>.Instance);

        // 1. Subpasta dentro de pasta Pública sempre herda Público
        var rootPublic = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "Publico",
            ParentPath: "/",
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Public), "admin");

        var childAttemptPrivate = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "SubPrivada",
            ParentPath: rootPublic.Path,
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Private), "admin");
        Assert.That(childAttemptPrivate.Visibility, Is.EqualTo(FileVisibility.Public));

        // 2. Alterar visibilidade diretamente em subpasta é bloqueado
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.UpdateFolderAsync(childAttemptPrivate.Id, new UpdateManagedFileFolderRequest(Visibility: FileVisibility.Private)));

        // 3. Pasta raiz Privada -> alterar para Público propaga em cascata para subpastas e arquivos
        var rootPrivate = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "Cofre",
            ParentPath: "/",
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Private), "admin");

        var subPrivate = await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "Guias",
            ParentPath: rootPrivate.Path,
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Public), "admin");
        Assert.That(subPrivate.Visibility, Is.EqualTo(FileVisibility.Private));

        var fileInSub = MakeFile("manual-pdf", FileScope.Global, null, null, FileVisibility.Private);
        fileInSub.FolderPath = subPrivate.Path;
        db.ManagedFiles.Add(fileInSub);
        await db.SaveChangesAsync();

        await service.UpdateFolderAsync(rootPrivate.Id, new UpdateManagedFileFolderRequest(Visibility: FileVisibility.Public));

        var reloadedSub = await service.GetFolderByIdAsync(subPrivate.Id);
        var reloadedFile = await service.GetByIdAsync(fileInSub.Id);
        Assert.Multiple(() =>
        {
            Assert.That(reloadedSub?.Visibility, Is.EqualTo(FileVisibility.Public));
            Assert.That(reloadedFile?.Visibility, Is.EqualTo(FileVisibility.Public));
        });

        // 4. Mover arquivo privado da raiz para pasta Pública atualiza a visibilidade para Público
        var loosePrivate = MakeFile("solto", FileScope.Global, null, null, FileVisibility.Private);
        loosePrivate.FolderPath = "/";
        db.ManagedFiles.Add(loosePrivate);
        await db.SaveChangesAsync();

        var moved = await service.UpdateAsync(loosePrivate.Id, new UpdateManagedFileRequest(FolderPath: rootPublic.Path));
        Assert.That(moved.Visibility, Is.EqualTo(FileVisibility.Public));

        // 5. File Drop (Upload Link) não pode apontar para pasta Pública nem subpasta dela
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
                Title: "Upload Indevido",
                Description: null,
                ClientId: null,
                SiteId: null,
                TargetFolderPath: childAttemptPrivate.Path,
                ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
                RequirePasscode: false,
                Passcode: null,
                AllowMultiple: true,
                MaxFiles: 5,
                MaxFileSizeBytes: 10_000_000,
                MaxTotalSizeBytes: 50_000_000,
                AllowedExtensions: null,
                AllowedMimeTypes: null,
                FileRetentionDays: null,
                NotifyOnUpload: false), "admin"));

        // 6. Excluir pasta Pública que tem subpasta colidindo com pasta Privada existente na raiz sincroniza visibilidade para Privado
        await service.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "SubPrivada",
            ParentPath: "/",
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Private), "admin");
        var fileInCollidingSub = MakeFile("colisao", FileScope.Global, null, null, FileVisibility.Public);
        fileInCollidingSub.FolderPath = childAttemptPrivate.Path; // /Publico/SubPrivada
        db.ManagedFiles.Add(fileInCollidingSub);
        await db.SaveChangesAsync();

        await service.DeleteFolderAsync(rootPublic.Id, moveFilesToParent: true);
        var reloadedColliding = await service.GetByIdAsync(fileInCollidingSub.Id);
        Assert.Multiple(() =>
        {
            Assert.That(reloadedColliding?.FolderPath, Is.EqualTo("/SubPrivada"));
            Assert.That(reloadedColliding?.Visibility, Is.EqualTo(FileVisibility.Private));
        });
    }

    [Test]
    public async Task ManagedFileService_PublicWebOnly_And_DynamicFolderShareLink()
    {
        await using var db = CreateDb();
        var fileService = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(new InMemoryStubStorage()), config, NullLogger<FileLinkService>.Instance);

        // 1. Pasta PublicWebOnly aparece no /download, NÃO aparece nos agents e é bloqueada no File Drop
        var webFolder = await fileService.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "WebOnly",
            ParentPath: "/",
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.PublicWebOnly), "admin");

        var webFile = MakeFile("catalogo-pdf", FileScope.Global, null, null, FileVisibility.PublicWebOnly);
        webFile.FolderPath = webFolder.Path;
        db.ManagedFiles.Add(webFile);
        await db.SaveChangesAsync();

        var (pubFiles, _, pubFolders) = await fileService.ListPublicFilesAsync(null, null);
        Assert.That(pubFiles.Select(f => f.Name), Does.Contain("catalogo-pdf"));
        Assert.That(pubFolders.Select(f => f.Path), Does.Contain("/WebOnly"));

        var agentFiles = await fileService.ListForAgentAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.That(agentFiles.Select(f => f.Name), Does.Not.Contain("catalogo-pdf"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
                "Drop WebOnly", null, null, null, webFolder.Path, DateTime.UtcNow.AddDays(1),
                false, null, true, 5, 10_000_000, 50_000_000, null, null, null, false), "admin"));

        // 2. Link de Download dinâmico por pasta: rejeita "/" e reflete arquivos adicionados depois
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
                "Raiz proibida", null, null, null, null, DateTime.UtcNow.AddDays(1),
                false, null, null, FolderPath: "/"), "admin"));

        var pastaShare = await fileService.CreateFolderAsync(new CreateManagedFileFolderRequest(
            Name: "PastaShare",
            ParentPath: "/",
            Description: null,
            Scope: FileScope.Global,
            ClientId: null,
            SiteId: null,
            Visibility: FileVisibility.Private), "admin");

        var share = await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
            "Link Dinâmico", null, null, null, null, DateTime.UtcNow.AddDays(1),
            false, null, null, FolderPath: pastaShare.Path, FolderScope: FileScope.Global), "admin");

        Assert.That(share.FolderPath, Is.EqualTo("/PastaShare"));
        Assert.That(share.Files, Is.Empty);

        // Adiciona arquivo em /PastaShare e outro em /OutraPrivada após criar o link
        var addedInFolder = MakeFile("relatorio-novo", FileScope.Global, null, null, FileVisibility.Private);
        addedInFolder.FolderPath = "/PastaShare";
        var outsideFile = MakeFile("segredo-fora", FileScope.Global, null, null, FileVisibility.Private);
        outsideFile.FolderPath = "/OutraPrivada";
        db.ManagedFiles.AddRange(addedInFolder, outsideFile);
        await db.SaveChangesAsync();

        var publicInfo = await linkService.GetPublicShareInfoAsync(share.ShortCode, null);
        Assert.That(publicInfo.Files.Select(f => f.Name), Is.EquivalentTo(new[] { "relatorio-novo" }));

        var dlOk = await linkService.DownloadShareFileAsync(share.ShortCode, addedInFolder.Id, null, "1.2.3.4", "ua");
        Assert.That(dlOk.DownloadUrl, Does.Contain(addedInFolder.StorageObjectKey));

        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await linkService.DownloadShareFileAsync(share.ShortCode, outsideFile.Id, null, "1.2.3.4", "ua"));
    }

    [Test]
    public async Task FileLinkService_ShareLink_EnforcesPasscodeLockoutAndMaxDownloads()
    {
        await using var db = CreateDb();
        var file = MakeFile("installer", FileScope.Global, null, null, FileVisibility.Private);
        db.ManagedFiles.Add(file);
        await db.SaveChangesAsync();

        var storage = new InMemoryStubStorage();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "test-secret-key-for-share-session-token-123456"
        }).Build();

        var linkService = new FileLinkService(db, new StubStorageFactory(storage), config, NullLogger<FileLinkService>.Instance);

        var created = await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
            Title: "Pacote Cliente",
            Message: "Baixe o arquivo",
            ClientId: null,
            SiteId: null,
            FileIds: [file.Id],
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            RequirePasscode: true,
            Passcode: "123456",
            MaxDownloads: 1), "admin");

        // Sem sessão: não libera lista de arquivos
        var infoLocked = await linkService.GetPublicShareInfoAsync(created.ShortCode, null);
        Assert.That(infoLocked.Unlocked, Is.False);
        Assert.That(infoLocked.Files, Is.Empty);

        // Senha errada
        var bad = await linkService.VerifySharePasscodeAsync(created.ShortCode, "000000", "1.2.3.4", "ua");
        Assert.That(bad.Valid, Is.False);

        // Senha correta
        var ok = await linkService.VerifySharePasscodeAsync(created.ShortCode, "123456", "1.2.3.4", "ua");
        Assert.That(ok.Valid, Is.True);
        Assert.That(ok.SessionToken, Is.Not.Null.And.Not.Empty);

        // 1º download: sucesso
        var dl1 = await linkService.DownloadShareFileAsync(created.ShortCode, file.Id, ok.SessionToken, "1.2.3.4", "ua");
        Assert.That(dl1.DownloadUrl, Does.Contain(file.StorageObjectKey));

        // 2º download: bloqueado por MaxDownloads = 1
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.DownloadShareFileAsync(created.ShortCode, file.Id, ok.SessionToken, "1.2.3.4", "ua"));

        // Lockout após 10 falhas seguidas
        var link2 = await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
            "Lockout Test", null, null, null, [file.Id], DateTime.UtcNow.AddDays(1), true, "secret", null), "admin");
        for (var i = 0; i < 10; i++)
        {
            await linkService.VerifySharePasscodeAsync(link2.ShortCode, "wrong", "1.2.3.4", "ua");
        }
        var lockedRes = await linkService.VerifySharePasscodeAsync(link2.ShortCode, "secret", "1.2.3.4", "ua");
        Assert.That(lockedRes.Valid, Is.False);
        Assert.That(lockedRes.Error, Does.Contain("Muitas tentativas"));
    }

    [Test]
    public async Task FileLinkService_UploadLink_DeletesOversizedObjectFromS3OnComplete()
    {
        await using var db = CreateDb();
        var storage = new InMemoryStubStorage { NextMetadataSizeBytes = 50_000_000 }; // 50 MB real no S3
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(storage), config, NullLogger<FileLinkService>.Instance);

        var uploadLink = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Enviar Logs",
            Description: null,
            ClientId: null,
            SiteId: null,
            TargetFolderPath: "/logs",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            RequirePasscode: false,
            Passcode: null,
            AllowMultiple: false,
            MaxFiles: 1,
            MaxFileSizeBytes: 5_000_000, // 5 MB max
            MaxTotalSizeBytes: 5_000_000,
            AllowedExtensions: [".zip"],
            AllowedMimeTypes: ["application/zip"],
            FileRetentionDays: 30,
            NotifyOnUpload: false), "admin");

        var init = await linkService.InitiatePublicUploadAsync(
            uploadLink.ShortCode,
            new InitiatePublicUploadRequest("logs.zip", "application/zip", 1_000_000),
            null);

        // Cliente burlou e subiu 50 MB no S3 -> Complete deve rejeitar e apagar do S3!
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.CompletePublicUploadAsync(
                uploadLink.ShortCode,
                new CompletePublicUploadRequest(init.FileId, init.ObjectKey, "logs.zip", "application/zip", 1_000_000),
                null, "1.2.3.4", "ua"));

        Assert.That(storage.DeletedKeys, Contains.Item(init.ObjectKey));
        Assert.That(await db.ManagedFiles.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task FileLinkService_TicketUploadLink_CreatesTicketAttachmentOnComplete()
    {
        await using var db = CreateDb();
        var ticketId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var storage = new InMemoryStubStorage { NextMetadataSizeBytes = 2048 };
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(storage), config, NullLogger<FileLinkService>.Instance);

        var link = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Logs Máquina Externa",
            Description: null,
            ClientId: clientId,
            SiteId: null,
            TargetFolderPath: $"/chamados/{ticketId:N}",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            RequirePasscode: false,
            Passcode: null,
            AllowMultiple: true,
            MaxFiles: 5,
            MaxFileSizeBytes: 10_000_000,
            MaxTotalSizeBytes: 20_000_000,
            AllowedExtensions: [".zip"],
            AllowedMimeTypes: ["application/zip"],
            FileRetentionDays: null,
            NotifyOnUpload: true,
            TicketId: ticketId), "tech");

        var init = await linkService.InitiatePublicUploadAsync(
            link.ShortCode,
            new InitiatePublicUploadRequest("diag.zip", "application/zip", 2048),
            null);

        var summary = await linkService.CompletePublicUploadAsync(
            link.ShortCode,
            new CompletePublicUploadRequest(init.FileId, init.ObjectKey, "diag.zip", "application/zip", 2048),
            null, "1.2.3.4", "ua");

        var attachment = await db.Attachments.FirstOrDefaultAsync(a => a.EntityId == ticketId);
        Assert.Multiple(() =>
        {
            Assert.That(summary.FileName, Is.EqualTo("diag.zip"));
            Assert.That(attachment, Is.Not.Null);
            Assert.That(attachment!.EntityType, Is.EqualTo("Ticket"));
            Assert.That(attachment.StorageObjectKey, Is.EqualTo(init.ObjectKey));
        });
    }

    [Test]
    public async Task FileLinkService_CompletePublicUpload_NotifiesCreatorAndTicketAssigneeWhenEnabled()
    {
        await using var db = CreateDb();
        var creator = new Discovery.Core.Entities.Identity.User
        {
            Id = Guid.NewGuid(),
            Login = "tech.creator",
            Email = "creator@example.com",
            FullName = "Tech Creator",
            IsActive = true
        };
        var assignee = new Discovery.Core.Entities.Identity.User
        {
            Id = Guid.NewGuid(),
            Login = "tech.assignee",
            Email = "assignee@example.com",
            FullName = "Tech Assignee",
            IsActive = true
        };
        var ticketId = Guid.NewGuid();
        db.Users.AddRange(creator, assignee);
        db.Tickets.Add(new Ticket
        {
            Id = ticketId,
            ClientId = Guid.NewGuid(),
            WorkflowStateId = Guid.NewGuid(),
            Title = "Impressora sem rede",
            AssignedToUserId = assignee.Id
        });
        await db.SaveChangesAsync();

        var storage = new InMemoryStubStorage { NextMetadataSizeBytes = 4096 };
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "test-secret-for-unit-tests-123456"
        }).Build();
        var recorder = new RecordingNotificationService();
        var linkService = new FileLinkService(db, new StubStorageFactory(storage), cfg, NullLogger<FileLinkService>.Instance, recorder);

        var link = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Logs da impressora",
            Description: null,
            ClientId: null,
            SiteId: null,
            TargetFolderPath: $"/chamados/{ticketId:N}",
            RequirePasscode: false,
            Passcode: null,
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            AllowMultiple: true,
            MaxFiles: 3,
            MaxFileSizeBytes: 1024 * 1024,
            MaxTotalSizeBytes: 3 * 1024 * 1024,
            AllowedExtensions: [".zip"],
            AllowedMimeTypes: ["application/zip"],
            FileRetentionDays: null,
            NotifyOnUpload: true,
            TicketId: ticketId), creator.Login);

        var init = await linkService.InitiatePublicUploadAsync(
            link.ShortCode,
            new InitiatePublicUploadRequest("printer.zip", "application/zip", 4096),
            null);

        await linkService.CompletePublicUploadAsync(
            link.ShortCode,
            new CompletePublicUploadRequest(init.FileId, init.ObjectKey, "printer.zip", "application/zip", 4096),
            null, "10.0.0.5", "ua");

        Assert.Multiple(() =>
        {
            Assert.That(recorder.Published, Has.Count.EqualTo(2));
            Assert.That(recorder.Published.Select(p => p.RecipientUserId), Is.EquivalentTo(new[] { creator.Id, assignee.Id }));
            Assert.That(recorder.Published.All(p => p.EventType == "file.upload.completed"), Is.True);
            Assert.That(recorder.Published.All(p => p.Topic == "tickets"), Is.True);
        });
    }

    [Test]
    public async Task FileLinkService_CompletePublicUpload_DoesNotNotifyWhenDisabled()
    {
        await using var db = CreateDb();
        var storage = new InMemoryStubStorage { NextMetadataSizeBytes = 1024 };
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "test-secret-for-unit-tests-123456"
        }).Build();
        var recorder = new RecordingNotificationService();
        var linkService = new FileLinkService(db, new StubStorageFactory(storage), cfg, NullLogger<FileLinkService>.Instance, recorder);

        var link = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Envio silencioso",
            Description: null,
            ClientId: null,
            SiteId: null,
            TargetFolderPath: "/recebidos",
            RequirePasscode: false,
            Passcode: null,
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            AllowMultiple: false,
            MaxFiles: 1,
            MaxFileSizeBytes: 1024 * 1024,
            MaxTotalSizeBytes: 1024 * 1024,
            AllowedExtensions: [".zip"],
            AllowedMimeTypes: ["application/zip"],
            FileRetentionDays: null,
            NotifyOnUpload: false), "tech");

        var init = await linkService.InitiatePublicUploadAsync(
            link.ShortCode,
            new InitiatePublicUploadRequest("silent.zip", "application/zip", 1024),
            null);

        await linkService.CompletePublicUploadAsync(
            link.ShortCode,
            new CompletePublicUploadRequest(init.FileId, init.ObjectKey, "silent.zip", "application/zip", 1024),
            null, "10.0.0.6", "ua");

        Assert.That(recorder.Published, Is.Empty);
    }

    [Test]
    public void AgentFilesController_HasAllowAnonymous_ToBypassPortalRequireUserAuth()
    {
        var controllerType = typeof(Discovery.Api.Controllers.AgentFilesController);
        var hasAllowAnonymous = controllerType
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), inherit: true)
            .Any();

        Assert.That(hasAllowAnonymous, Is.True,
            "AgentFilesController precisa de [AllowAnonymous] para não ser bloqueado pelo filtro global RequireUserAuthAttribute (401 Autenticação necessária).");
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public List<NotificationPublishRequest> Published { get; } = [];

        public Task<AppNotification> PublishAsync(NotificationPublishRequest request, CancellationToken cancellationToken = default)
        {
            Published.Add(request);
            return Task.FromResult(new AppNotification
            {
                Id = Guid.NewGuid(),
                EventType = request.EventType,
                Topic = request.Topic,
                Title = request.Title,
                Message = request.Message,
                Severity = request.Severity,
                RecipientUserId = request.RecipientUserId,
                CreatedBy = request.CreatedBy
            });
        }

        public Task<IReadOnlyList<AppNotification>> GetRecentAsync(Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null, string? topic = null, NotificationSeverity? severity = null, bool? isRead = null, int limit = 50)
            => Task.FromResult<IReadOnlyList<AppNotification>>([]);

        public Task<bool> MarkAsReadAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null, string? recipientKey = null)
            => Task.FromResult(true);

        public Task<bool> DeleteAsync(Guid id, Guid? recipientUserId = null, Guid? recipientAgentId = null)
            => Task.FromResult(true);
    }

    private static FileUploadLink MakeLink(int maxFiles = 10) => new()
    {
        Id = Guid.NewGuid(),
        ShortCode = "sc-" + Guid.NewGuid().ToString("N")[..8],
        Title = "Link de teste",
        TargetFolderPath = "/recebidos",
        ExpiresAtUtc = DateTime.UtcNow.AddDays(7),
        AllowMultiple = true,
        MaxFiles = maxFiles,
        MaxFileSizeBytes = 100L * 1024 * 1024,
        MaxTotalSizeBytes = 500L * 1024 * 1024,
        CreatedAt = DateTime.UtcNow,
    };

    private static ManagedFile MakeDropFile(Guid linkId, long sizeBytes)
    {
        var f = MakeFile("drop-" + Guid.NewGuid().ToString("N")[..6], FileScope.Global, null, null, FileVisibility.Private);
        f.Source = FileSource.ClientUploadLink;
        f.SourceUploadLinkId = linkId;
        f.SizeBytes = sizeBytes;
        return f;
    }

    /// <summary>
    /// Invoca o metodo REAL do job (PurgeExpiredFilesAsync), com IServiceProvider de
    /// verdade, para exercitar o caminho de DI (servico resolvido DENTRO do scope).
    /// </summary>
    private static async Task RunExpiredCleanupAsync(DiscoveryDbContext db, DateTime now)
    {
        var expired = await db.ManagedFiles
            .Where(f => f.DeletedAt == null && f.ExpiresAtUtc != null && f.ExpiresAtUtc <= now)
            .Take(200)
            .ToListAsync();

        var storage = new InMemoryStubStorage();
        var services = new ServiceCollection();
        services.AddScoped<IManagedFileService>(_ =>
            new ManagedFileService(db, new StubStorageFactory(storage), NullLogger<ManagedFileService>.Instance));
        var provider = services.BuildServiceProvider();

        using var scope = provider.CreateScope();
        await Discovery.Api.Services.Quartz.FileHubCleanupJob.PurgeExpiredFilesAsync(
            db, scope.ServiceProvider, storage, expired, now);
    }

    // ── task-24 BUG A: contador do link reflete apenas arquivos VIVOS ──

    [Test]
    public async Task DeleteAsync_DecrementsUploadLinkCounters_ForLinkedFile()
    {
        await using var db = CreateDb();
        var link = MakeLink();
        db.FileUploadLinks.Add(link);
        var f1 = MakeDropFile(link.Id, 1000);
        var f2 = MakeDropFile(link.Id, 2000);
        db.ManagedFiles.AddRange(f1, f2);
        link.UploadedFilesCount = 2;
        link.UploadedTotalBytes = 3000;
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        await service.DeleteAsync(f1.Id);

        var after = await db.FileUploadLinks.AsNoTracking().FirstAsync(l => l.Id == link.Id);
        Assert.Multiple(() =>
        {
            Assert.That(after.UploadedFilesCount, Is.EqualTo(1));
            Assert.That(after.UploadedTotalBytes, Is.EqualTo(2000));
        });
    }

    [Test]
    public async Task DeleteAsync_AllFilesOfLink_LeavesCountersAtZero()
    {
        await using var db = CreateDb();
        var link = MakeLink();
        db.FileUploadLinks.Add(link);
        var f1 = MakeDropFile(link.Id, 500);
        var f2 = MakeDropFile(link.Id, 700);
        var f3 = MakeDropFile(link.Id, 900);
        db.ManagedFiles.AddRange(f1, f2, f3);
        link.UploadedFilesCount = 3;
        link.UploadedTotalBytes = 2100;
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        await service.DeleteAsync(f1.Id);
        await service.DeleteAsync(f2.Id);
        await service.DeleteAsync(f3.Id);

        var after = await db.FileUploadLinks.AsNoTracking().FirstAsync(l => l.Id == link.Id);
        Assert.Multiple(() =>
        {
            Assert.That(after.UploadedFilesCount, Is.EqualTo(0));
            Assert.That(after.UploadedTotalBytes, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task DeleteAsync_FileWithoutUploadLink_DoesNotBreak()
    {
        await using var db = CreateDb();
        var plain = MakeFile("avulso", FileScope.Global, null, null, FileVisibility.Private);
        db.ManagedFiles.Add(plain);
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        await service.DeleteAsync(plain.Id); // nao deve lancar

        var after = await db.ManagedFiles.AsNoTracking().FirstAsync(f => f.Id == plain.Id);
        Assert.That(after.DeletedAt, Is.Not.Null);
    }

    [Test]
    public async Task ListAsync_ByUploadLink_DoesNotReturnDeletedFiles()
    {
        await using var db = CreateDb();
        var link = MakeLink();
        db.FileUploadLinks.Add(link);
        var vivo = MakeDropFile(link.Id, 100);
        var excluido = MakeDropFile(link.Id, 200);
        db.ManagedFiles.AddRange(vivo, excluido);
        link.UploadedFilesCount = 2;
        link.UploadedTotalBytes = 300;
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        await service.DeleteAsync(excluido.Id);

        var listed = await service.ListAsync(new ManagedFileFilter(SourceUploadLinkId: link.Id));
        Assert.Multiple(() =>
        {
            Assert.That(listed.Items.Select(i => i.Id), Does.Contain(vivo.Id));
            Assert.That(listed.Items.Select(i => i.Id), Does.Not.Contain(excluido.Id));
            Assert.That(listed.Items.Count(), Is.EqualTo(1));
        });

        var after = await db.FileUploadLinks.AsNoTracking().FirstAsync(l => l.Id == link.Id);
        Assert.That(after.UploadedFilesCount, Is.EqualTo(listed.Items.Count()));
    }

    // ── task-24 BUG B: auditoria de pasta/link/upload administrativo ──

    [Test]
    public async Task CreateAndDeleteFolder_WriteAuditEvents()
    {
        await using var db = CreateDb();
        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);

        var folder = await service.CreateFolderAsync(
            new CreateManagedFileFolderRequest(
                Name: "Contratos", ParentPath: "/", Description: null,
                Scope: FileScope.Global, ClientId: null, SiteId: null, Visibility: FileVisibility.Private),
            actor: "tecnico@empresa.com");

        var created = await db.FileAccessLogs.AsNoTracking().Where(l => l.EventType == "folder_created").ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(created, Has.Count.EqualTo(1));
            Assert.That(created[0].DetailsJson, Does.Contain("tecnico@empresa.com"));
            Assert.That(created[0].DetailsJson, Does.Contain("Contratos"));
        });

        await service.DeleteFolderAsync(folder.Id);

        var deleted = await db.FileAccessLogs.AsNoTracking().Where(l => l.EventType == "folder_deleted").ToListAsync();
        Assert.That(deleted, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task CreateAndRevokeLinks_WriteAuditEvents()
    {
        await using var db = CreateDb();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(new InMemoryStubStorage()), config, NullLogger<FileLinkService>.Instance);

        var up = await linkService.CreateUploadLinkAsync(
            new CreateUploadLinkRequest(
                Title: "Envio de documentos", Description: null, ClientId: null, SiteId: null,
                TargetFolderPath: "/recebidos", RequirePasscode: false, Passcode: null,
                ExpiresAtUtc: DateTime.UtcNow.AddDays(3), AllowMultiple: true, MaxFiles: 5,
                MaxFileSizeBytes: 1024 * 1024, MaxTotalSizeBytes: 5 * 1024 * 1024,
                AllowedExtensions: null, AllowedMimeTypes: null, FileRetentionDays: null,
                NotifyOnUpload: false, TicketId: null),
            actor: "admin@empresa.com");

        await linkService.RevokeUploadLinkAsync(up.Id, "admin@empresa.com");

        var events = await db.FileAccessLogs.AsNoTracking()
            .Where(l => l.EventType == "upload_link_created" || l.EventType == "upload_link_revoked")
            .OrderBy(l => l.CreatedAt).ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(events.Select(e => e.EventType),
                Is.EqualTo(new[] { "upload_link_created", "upload_link_revoked" }));
            Assert.That(events.All(e => e.UploadLinkId == up.Id), Is.True);
            Assert.That(events.All(e => e.DetailsJson!.Contains("admin@empresa.com")), Is.True);
            Assert.That(events.Any(e => e.DetailsJson!.Contains("Passcode", StringComparison.OrdinalIgnoreCase)), Is.False);
        });
    }

    [Test]
    public async Task ListAccessLogs_SupportsMultipleEventTypes_AndSingleType()
    {
        await using var db = CreateDb();
        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);

        db.FileAccessLogs.AddRange(
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "folder_created", CreatedAt = DateTime.UtcNow },
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "folder_deleted", CreatedAt = DateTime.UtcNow },
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "share_download", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var multi = await service.ListAccessLogsAsync(new[] { "folder_created", "folder_deleted" });
        var single = await service.ListAccessLogsAsync("share_download");
        var all = await service.ListAccessLogsAsync((string?)null);

        Assert.Multiple(() =>
        {
            Assert.That(multi.Select(l => l.EventType).OrderBy(t => t),
                Is.EqualTo(new[] { "folder_created", "folder_deleted" }));
            Assert.That(single, Has.Count.EqualTo(1));
            Assert.That(all, Has.Count.EqualTo(3));
        });
    }

    // ── task-28 GAP 1+2: o JOB de TTL recalcula e audita (metodo REAL do job) ──

    [Test]
    public async Task ExpiredCleanupJob_RecalculatesUploadLinkCounters()
    {
        await using var db = CreateDb();
        var link = MakeLink();
        db.FileUploadLinks.Add(link);
        var expirado1 = MakeDropFile(link.Id, 1000);
        expirado1.ExpiresAtUtc = DateTime.UtcNow.AddHours(-2);
        var expirado2 = MakeDropFile(link.Id, 2000);
        expirado2.ExpiresAtUtc = DateTime.UtcNow.AddHours(-1);
        var aindaVivo = MakeDropFile(link.Id, 500);
        aindaVivo.ExpiresAtUtc = DateTime.UtcNow.AddDays(5);
        db.ManagedFiles.AddRange(expirado1, expirado2, aindaVivo);
        link.UploadedFilesCount = 3;
        link.UploadedTotalBytes = 3500;
        await db.SaveChangesAsync();

        await RunExpiredCleanupAsync(db, DateTime.UtcNow);

        var after = await db.FileUploadLinks.AsNoTracking().FirstAsync(l => l.Id == link.Id);
        Assert.Multiple(() =>
        {
            Assert.That(after.UploadedFilesCount, Is.EqualTo(1), "so o arquivo nao-expirado conta");
            Assert.That(after.UploadedTotalBytes, Is.EqualTo(500));
        });
    }

    [Test]
    public async Task ExpiredCleanupJob_WritesAuditEvent_PerFile()
    {
        await using var db = CreateDb();
        var link = MakeLink();
        db.FileUploadLinks.Add(link);
        var expirado = MakeDropFile(link.Id, 1234);
        expirado.ExpiresAtUtc = DateTime.UtcNow.AddHours(-1);
        db.ManagedFiles.Add(expirado);
        await db.SaveChangesAsync();

        await RunExpiredCleanupAsync(db, DateTime.UtcNow);

        var logs = await db.FileAccessLogs.AsNoTracking()
            .Where(l => l.EventType == "file_expired_cleanup").ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(logs, Has.Count.EqualTo(1), "um evento por arquivo limpo");
            Assert.That(logs[0].ManagedFileId, Is.EqualTo(expirado.Id));
            Assert.That(logs[0].UploadLinkId, Is.EqualTo(link.Id));
            Assert.That(logs[0].DetailsJson, Does.Contain("expired_ttl"));
        });
    }

    // ── task-28 GAP 3: filtro de auditoria por arquivo (server-side) ──

    [Test]
    public async Task ListAccessLogs_FiltersByManagedFileId_WithoutTruncating()
    {
        await using var db = CreateDb();
        var alvo = Guid.NewGuid();
        var outro = Guid.NewGuid();

        for (var i = 0; i < 150; i++)
        {
            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = Guid.NewGuid(), EventType = "public_download",
                ManagedFileId = outro, CreatedAt = DateTime.UtcNow.AddMinutes(i),
            });
        }
        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = Guid.NewGuid(), EventType = "file_deleted",
            ManagedFileId = alvo, CreatedAt = DateTime.UtcNow.AddDays(-10),
        });
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        var semFiltro = await service.ListAccessLogsAsync((string?)null, 100);
        var comFiltro = await service.ListAccessLogsAsync((string?)null, 100, alvo);

        Assert.Multiple(() =>
        {
            Assert.That(semFiltro.Any(l => l.ManagedFileId == alvo), Is.False,
                "sem filtro o Take corta o evento antigo (bug do modal)");
            Assert.That(comFiltro, Has.Count.EqualTo(1), "com filtro por arquivo o evento aparece");
            Assert.That(comFiltro.All(l => l.ManagedFileId == alvo), Is.True);
        });
    }

    [Test]
    public async Task ListAccessLogs_ByManagedFileId_WorksWithSingleAndMultipleTypes()
    {
        await using var db = CreateDb();
        var alvo = Guid.NewGuid();
        db.FileAccessLogs.AddRange(
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "folder_created", ManagedFileId = alvo, CreatedAt = DateTime.UtcNow },
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "file_deleted", ManagedFileId = alvo, CreatedAt = DateTime.UtcNow.AddSeconds(1) },
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "folder_deleted", ManagedFileId = Guid.NewGuid(), CreatedAt = DateTime.UtcNow.AddSeconds(2) });
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);
        var tipoUnico = await service.ListAccessLogsAsync("folder_created", 100, alvo);
        var tiposMultiplos = await service.ListAccessLogsAsync(new[] { "folder_created", "file_deleted" }, 100, alvo);
        var todos = await service.ListAccessLogsAsync((string?)null, 100, alvo);

        Assert.Multiple(() =>
        {
            Assert.That(tipoUnico, Has.Count.EqualTo(1), "contrato antigo preservado");
            Assert.That(tiposMultiplos, Has.Count.EqualTo(2), "sobrecarga eventTypes preservada");
            Assert.That(todos, Has.Count.EqualTo(2));
            Assert.That(todos.All(l => l.ManagedFileId == alvo), Is.True);
        });
    }

    // ── task-31: editar / desativar links + auditoria por link ──

    [Test]
    public async Task UpdateUploadLink_PersistsEdits_AndKeepsIdentity()
    {
        await using var db = CreateDb();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(new InMemoryStubStorage()), config, NullLogger<FileLinkService>.Instance);

        var criado = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Original", Description: "d", ClientId: null, SiteId: null, TargetFolderPath: "/recebidos",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(3), RequirePasscode: false, Passcode: null,
            AllowMultiple: true, MaxFiles: 5, MaxFileSizeBytes: 1024, MaxTotalSizeBytes: 4096,
            AllowedExtensions: null, AllowedMimeTypes: null, FileRetentionDays: null,
            NotifyOnUpload: false, TicketId: null), "admin@empresa.com");

        var novaValidade = DateTime.UtcNow.AddDays(10);
        var editado = await linkService.UpdateUploadLinkAsync(criado.Id, new UpdateUploadLinkRequest(
            Title: "Editado", MaxFiles: 42, MaxFileSizeBytes: 2048, ExpiresAtUtc: novaValidade),
            "editor@empresa.com");

        Assert.Multiple(() =>
        {
            Assert.That(editado.Title, Is.EqualTo("Editado"));
            Assert.That(editado.MaxFiles, Is.EqualTo(42));
            Assert.That(editado.MaxFileSizeBytes, Is.EqualTo(2048));
            Assert.That(editado.ExpiresAtUtc, Is.EqualTo(novaValidade).Within(TimeSpan.FromSeconds(2)));
            // Identidade/historico NAO podem mudar:
            Assert.That(editado.ShortCode, Is.EqualTo(criado.ShortCode), "ShortCode e identidade");
            Assert.That(editado.CreatedAt, Is.EqualTo(criado.CreatedAt), "CreatedAt e historico");
            Assert.That(editado.CreatedBy, Is.EqualTo(criado.CreatedBy));
            Assert.That(editado.UploadedFilesCount, Is.EqualTo(criado.UploadedFilesCount), "contador e derivado");
            Assert.That(editado.UploadedTotalBytes, Is.EqualTo(criado.UploadedTotalBytes));
        });

        // Campos nao informados (null) permanecem intactos.
        Assert.That(editado.Description, Is.EqualTo("d"));
        Assert.That(editado.AllowMultiple, Is.True);
    }

    [Test]
    public async Task UpdateShareLink_PersistsEdits_AndDisablingPasscodeClearsHash()
    {
        await using var db = CreateDb();
        var arquivo = MakeFile("doc", FileScope.Global, null, null, FileVisibility.Public);
        db.ManagedFiles.Add(arquivo);
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(new InMemoryStubStorage()), config, NullLogger<FileLinkService>.Instance);

        var criado = await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
            Title: "Doc", Message: "m", ClientId: null, SiteId: null, FileIds: new[] { arquivo.Id },
            ExpiresAtUtc: DateTime.UtcNow.AddDays(2), RequirePasscode: true, Passcode: "segredo",
            MaxDownloads: 5), "admin@empresa.com");

        var link = await db.FileShareLinks.FirstAsync(l => l.Id == criado.Id);
        Assert.That(link.PasscodeHash, Is.Not.Null, "hash gravado na criacao");
        var hashAntes = link.PasscodeHash;

        // 1) editar titulo e limite
        var editado = await linkService.UpdateShareLinkAsync(criado.Id,
            new UpdateShareLinkRequest(Title: "Doc v2", MaxDownloads: 9), "editor@empresa.com");
        Assert.Multiple(() =>
        {
            Assert.That(editado.Title, Is.EqualTo("Doc v2"));
            Assert.That(editado.MaxDownloads, Is.EqualTo(9));
            Assert.That(editado.ShortCode, Is.EqualTo(criado.ShortCode), "ShortCode intacto");
            Assert.That(editado.CreatedAt, Is.EqualTo(criado.CreatedAt), "CreatedAt intacto");
            Assert.That(editado.DownloadCount, Is.EqualTo(criado.DownloadCount), "contador intacto");
        });

        // 2) RequirePasscode true -> false deve LIMPAR o hash
        await linkService.UpdateShareLinkAsync(criado.Id, new UpdateShareLinkRequest(RequirePasscode: false), "editor@empresa.com");
        var depois = await db.FileShareLinks.AsNoTracking().FirstAsync(l => l.Id == criado.Id);
        Assert.Multiple(() =>
        {
            Assert.That(depois.RequirePasscode, Is.False);
            Assert.That(depois.PasscodeHash, Is.Null, "desligar a senha invalida o hash antigo");
            Assert.That(depois.PasscodeHash, Is.Not.EqualTo(hashAntes));
        });

        // 3) true sem senha e sem hash existente -> erro de validacao
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.UpdateShareLinkAsync(criado.Id, new UpdateShareLinkRequest(RequirePasscode: true), "e@e.com"));

        // 4) validade no passado -> erro
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.UpdateShareLinkAsync(criado.Id, new UpdateShareLinkRequest(ExpiresAtUtc: DateTime.UtcNow.AddDays(-1)), "e@e.com"));
    }

    [Test]
    public async Task DisabledLink_BlocksPublicAccess_AndReenableRestores()
    {
        await using var db = CreateDb();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var storage = new InMemoryStubStorage();
        var linkService = new FileLinkService(db, new StubStorageFactory(storage), config, NullLogger<FileLinkService>.Instance);

        var criado = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Drop", Description: null, ClientId: null, SiteId: null, TargetFolderPath: "/recebidos",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(3), RequirePasscode: false, Passcode: null,
            AllowMultiple: true, MaxFiles: 5, MaxFileSizeBytes: 1024, MaxTotalSizeBytes: 4096,
            AllowedExtensions: null, AllowedMimeTypes: null, FileRetentionDays: null,
            NotifyOnUpload: false, TicketId: null), "admin@empresa.com");

        // Antes de desativar: acesso publico permitido.
        var infoAntes = await linkService.GetPublicUploadInfoAsync(criado.ShortCode, null);
        Assert.That(infoAntes.IsDisabled, Is.False);
        var uploadAntes = await linkService.InitiatePublicUploadAsync(criado.ShortCode,
            new InitiatePublicUploadRequest("a.txt", "text/plain", 10), null);
        Assert.That(uploadAntes.FileId, Is.Not.EqualTo(Guid.Empty), "upload publico funciona antes de desativar");

        // DESATIVAR
        var desativado = await linkService.SetUploadLinkDisabledAsync(criado.Id, true, "admin@empresa.com");
        Assert.Multiple(() =>
        {
            Assert.That(desativado.IsDisabled, Is.True);
            Assert.That(desativado.IsRevoked, Is.False, "desativar NAO revoga");
        });

        // PROVA: o acesso publico tem de ser BLOQUEADO.
        var infoDepois = await linkService.GetPublicUploadInfoAsync(criado.ShortCode, null);
        Assert.That(infoDepois.IsDisabled, Is.True);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.InitiatePublicUploadAsync(criado.ShortCode,
                new InitiatePublicUploadRequest("b.txt", "text/plain", 10), null),
            "link desativado nao pode iniciar upload publico");

        var verify = await linkService.VerifyUploadPasscodeAsync(criado.ShortCode, "x", null, null);
        Assert.That(verify.Valid, Is.False, "verificacao de contra-senha tambem bloqueia");

        // REATIVAR volta a permitir.
        var reativado = await linkService.SetUploadLinkDisabledAsync(criado.Id, false, "admin@empresa.com");
        Assert.That(reativado.IsDisabled, Is.False);
        var uploadDepois = await linkService.InitiatePublicUploadAsync(criado.ShortCode,
            new InitiatePublicUploadRequest("c.txt", "text/plain", 10), null);
        Assert.That(uploadDepois.FileId, Is.Not.EqualTo(Guid.Empty), "reativar volta a permitir");
    }

    [Test]
    public async Task DisabledShareLink_BlocksPublicAccess()
    {
        await using var db = CreateDb();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var arquivo = MakeFile("doc", FileScope.Global, null, null, FileVisibility.Public);
        db.ManagedFiles.Add(arquivo);
        await db.SaveChangesAsync();
        var linkService = new FileLinkService(db, new StubStorageFactory(new InMemoryStubStorage()), config, NullLogger<FileLinkService>.Instance);

        var criado = await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
            Title: "Doc", Message: null, ClientId: null, SiteId: null, FileIds: new[] { arquivo.Id },
            ExpiresAtUtc: DateTime.UtcNow.AddDays(2), RequirePasscode: false, Passcode: null,
            MaxDownloads: null), "admin@empresa.com");

        await linkService.SetShareLinkDisabledAsync(criado.Id, true, "admin@empresa.com");

        var verify = await linkService.VerifySharePasscodeAsync(criado.ShortCode, "x", null, null);
        Assert.That(verify.Valid, Is.False, "verificacao bloqueia link desativado");

        // Desativado nem expoe a lista de arquivos.
        var infoDesativado = await linkService.GetPublicShareInfoAsync(criado.ShortCode, null);
        Assert.That(infoDesativado.Files, Is.Empty, "link desativado nao expoe arquivos");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.DownloadShareFileAsync(criado.ShortCode, Guid.NewGuid(), null, null, null),
            "download publico bloqueado quando desativado");

        // Reativar volta a permitir: com o arquivo REAL do link o download funciona.
        await linkService.SetShareLinkDisabledAsync(criado.Id, false, "admin@empresa.com");
        var infoReativado = await linkService.GetPublicShareInfoAsync(criado.ShortCode, null);
        Assert.Multiple(() =>
        {
            Assert.That(infoReativado.IsDisabled, Is.False);
            Assert.That(infoReativado.Files.Select(f => f.Id), Does.Contain(arquivo.Id),
                "reativado volta a expor os arquivos");
        });

        var baixado = await linkService.DownloadShareFileAsync(criado.ShortCode, arquivo.Id, null, null, null);
        Assert.That(baixado.DownloadUrl, Is.Not.Null.And.Not.Empty, "download publico volta a funcionar apos reativar");
    }

    [Test]
    public async Task EditAndDisable_WriteAuditEvents_WithActor()
    {
        await using var db = CreateDb();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var linkService = new FileLinkService(db, new StubStorageFactory(new InMemoryStubStorage()), config, NullLogger<FileLinkService>.Instance);

        var up = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Drop", Description: null, ClientId: null, SiteId: null, TargetFolderPath: "/recebidos",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(3), RequirePasscode: false, Passcode: null,
            AllowMultiple: true, MaxFiles: 5, MaxFileSizeBytes: 1024, MaxTotalSizeBytes: 4096,
            AllowedExtensions: null, AllowedMimeTypes: null, FileRetentionDays: null,
            NotifyOnUpload: false, TicketId: null), "admin@empresa.com");

        await linkService.UpdateUploadLinkAsync(up.Id, new UpdateUploadLinkRequest(Title: "Drop v2"), "editor@empresa.com");
        await linkService.SetUploadLinkDisabledAsync(up.Id, true, "editor@empresa.com");
        await linkService.SetUploadLinkDisabledAsync(up.Id, false, "editor@empresa.com");

        var eventos = await db.FileAccessLogs.AsNoTracking()
            .Where(l => l.EventType == "upload_link_updated"
                        || l.EventType == "upload_link_disabled"
                        || l.EventType == "upload_link_enabled")
            .OrderBy(l => l.CreatedAt)
            .ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(eventos.Select(e => e.EventType),
                Is.EqualTo(new[] { "upload_link_updated", "upload_link_disabled", "upload_link_enabled" }));
            Assert.That(eventos.All(e => e.UploadLinkId == up.Id), Is.True, "apontam para o link");
            Assert.That(eventos.All(e => e.DetailsJson!.Contains("editor@empresa.com")), Is.True, "ator registrado");
            // Nunca registrar segredo.
            // O nome do CAMPO "requirePasscode" pode aparecer; o que nunca pode aparecer e o
            // VALOR sensivel (hash/senha).
            Assert.That(eventos.Any(e => e.DetailsJson!.Contains("PasscodeHash", StringComparison.OrdinalIgnoreCase)), Is.False);
        });
    }

    [Test]
    public async Task ListAccessLogs_FiltersByLinkId_BeforeTake()
    {
        await using var db = CreateDb();
        var alvoShare = Guid.NewGuid();
        var alvoUpload = Guid.NewGuid();
        var outro = Guid.NewGuid();

        // Muitos eventos de OUTROS links, mais recentes: sem filtro no servidor, o Take
        // cortaria o evento do alvo e o historico do link apareceria vazio.
        for (var i = 0; i < 150; i++)
        {
            db.FileAccessLogs.Add(new FileAccessLog
            {
                Id = Guid.NewGuid(), EventType = "share_download",
                ShareLinkId = outro, CreatedAt = DateTime.UtcNow.AddMinutes(i),
            });
        }
        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = Guid.NewGuid(), EventType = "share_download",
            ShareLinkId = alvoShare, CreatedAt = DateTime.UtcNow.AddDays(-10),
        });
        db.FileAccessLogs.Add(new FileAccessLog
        {
            Id = Guid.NewGuid(), EventType = "upload_completed",
            UploadLinkId = alvoUpload, CreatedAt = DateTime.UtcNow.AddDays(-20),
        });
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);

        var semFiltro = await service.ListAccessLogsAsync((string?)null, 100);
        var porShare = await service.ListAccessLogsAsync((string?)null, 100, null, alvoShare, null);
        var porUpload = await service.ListAccessLogsAsync((string?)null, 100, null, null, alvoUpload);

        Assert.Multiple(() =>
        {
            Assert.That(semFiltro.Any(l => l.ShareLinkId == alvoShare), Is.False,
                "sem filtro o Take corta o evento antigo (o bug que evitamos)");
            Assert.That(porShare, Has.Count.EqualTo(1), "filtro por shareLinkId acha o alvo");
            Assert.That(porShare.All(l => l.ShareLinkId == alvoShare), Is.True, "SO eventos daquele link");
            Assert.That(porUpload, Has.Count.EqualTo(1), "filtro por uploadLinkId acha o alvo");
            Assert.That(porUpload.All(l => l.UploadLinkId == alvoUpload), Is.True);
        });
    }

    [Test]
    public async Task ListAccessLogs_LinkFilters_KeepOldContract()
    {
        await using var db = CreateDb();
        var alvo = Guid.NewGuid();
        db.FileAccessLogs.AddRange(
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "share_link_disabled", ShareLinkId = alvo, CreatedAt = DateTime.UtcNow },
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "share_link_enabled", ShareLinkId = alvo, CreatedAt = DateTime.UtcNow.AddSeconds(1) },
            new FileAccessLog { Id = Guid.NewGuid(), EventType = "public_download", CreatedAt = DateTime.UtcNow.AddSeconds(2) });
        await db.SaveChangesAsync();

        var service = new ManagedFileService(db, new StubStorageFactory(new InMemoryStubStorage()), NullLogger<ManagedFileService>.Instance);

        var tiposMultiplos = await service.ListAccessLogsAsync(
            new[] { "share_link_disabled", "share_link_enabled" }, 100, null, alvo, null);
        var tipoUnico = await service.ListAccessLogsAsync("share_link_disabled", 100, null, alvo, null);
        var todos = await service.ListAccessLogsAsync((string?)null);

        Assert.Multiple(() =>
        {
            Assert.That(tiposMultiplos, Has.Count.EqualTo(2), "eventTypes + shareLinkId combinam");
            Assert.That(tipoUnico, Has.Count.EqualTo(1), "eventType unico + shareLinkId combinam");
            Assert.That(todos, Has.Count.EqualTo(3), "contrato antigo (sem filtro) intacto");
        });
    }

    [Test]
    public async Task FileLinkService_EmailBoundLink_SendsNotificationAndEnforcesFiveMinuteOtp()
    {
        await using var db = CreateDb();
        var file = MakeFile("manual-seguro", FileScope.Global, null, null, FileVisibility.Private);
        db.ManagedFiles.Add(file);
        await db.SaveChangesAsync();

        var storage = new InMemoryStubStorage();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "test-secret-key-for-otp-tests-123456789"
        }).Build();
        var emailSender = new StubEmailSender();
        var emailResolver = new StubEmailSettingsResolver();
        var templateRenderer = new Discovery.Infrastructure.Services.Email.EmailTemplateRenderer();

        var linkService = new FileLinkService(
            db,
            new StubStorageFactory(storage),
            config,
            NullLogger<FileLinkService>.Instance,
            notificationService: null,
            emailSender: emailSender,
            emailSettingsResolver: emailResolver,
            emailTemplateRenderer: templateRenderer);

        // 1. Share Link com notificação e OTP por e-mail
        var share = await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
            Title: "Relatório Confidencial",
            Message: "Acesse os arquivos.",
            ClientId: null,
            SiteId: null,
            FileIds: [file.Id],
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            RequirePasscode: true,
            Passcode: null,
            MaxDownloads: null,
            RecipientEmail: "cliente@empresa.com.br",
            NotifyByEmail: true,
            PasscodeMode: FileLinkPasscodeMode.EmailOtp), "admin", publicBaseUrl: "https://rmm.empresa.com.br");

        Assert.Multiple(() =>
        {
            Assert.That(share.RecipientEmail, Is.EqualTo("cliente@empresa.com.br"));
            Assert.That(share.PasscodeMode, Is.EqualTo(FileLinkPasscodeMode.EmailOtp));
            Assert.That(share.EmailNotificationSent, Is.True);
            Assert.That(emailSender.SentMessages, Has.Count.EqualTo(1));
            Assert.That(emailSender.SentMessages[0].To, Is.EqualTo("cliente@empresa.com.br"));
            Assert.That(emailSender.SentMessages[0].TextBody, Does.Contain($"/download/share/{share.ShortCode}"));
        });

        // 2. E-mail errado não dispara OTP (anti-enumeração)
        var mismatchOtp = await linkService.RequestShareOtpAsync(share.ShortCode, "invasor@outro.com", "1.1.1.1", "ua");
        Assert.Multiple(() =>
        {
            Assert.That(mismatchOtp.Sent, Is.True);
            Assert.That(emailSender.SentMessages, Has.Count.EqualTo(1), "não deve enviar e-mail para endereço diferente");
        });

        // 3. E-mail correto dispara código de 6 dígitos
        var okOtp = await linkService.RequestShareOtpAsync(share.ShortCode, "cliente@empresa.com.br", "1.1.1.1", "ua");
        Assert.Multiple(() =>
        {
            Assert.That(okOtp.Sent, Is.True);
            Assert.That(okOtp.ExpiresInSeconds, Is.EqualTo(300));
            Assert.That(emailSender.SentMessages, Has.Count.EqualTo(2));
        });

        var otpBody = emailSender.SentMessages[1].TextBody ?? "";
        var match = System.Text.RegularExpressions.Regex.Match(otpBody, @"\b(\d{6})\b");
        Assert.That(match.Success, Is.True, "o e-mail de OTP deve conter código de 6 dígitos");
        var code = match.Groups[1].Value;

        // 4. Cooldown de 60s impede reenvio imediato
        var cooldownResp = await linkService.RequestShareOtpAsync(share.ShortCode, "cliente@empresa.com.br", "1.1.1.1", "ua");
        Assert.That(cooldownResp.Sent, Is.False);
        Assert.That(cooldownResp.ResendAfterSeconds, Is.GreaterThan(0));

        // 5. Código correto + e-mail correto libera sessão e invalida o OTP (uso único)
        var verifyOk = await linkService.VerifySharePasscodeAsync(share.ShortCode, code, "1.1.1.1", "ua", email: "cliente@empresa.com.br");
        Assert.That(verifyOk.Valid, Is.True);
        Assert.That(verifyOk.SessionToken, Is.Not.Null.And.Not.Empty);

        var verifyReuse = await linkService.VerifySharePasscodeAsync(share.ShortCode, code, "1.1.1.1", "ua", email: "cliente@empresa.com.br");
        Assert.That(verifyReuse.Valid, Is.False, "OTP não pode ser reutilizado");

        // 6. Upload Link com OTP expirado (> 5 min) deve falhar
        var upload = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Envio Seguro",
            Description: null,
            ClientId: null,
            SiteId: null,
            TargetFolderPath: "/recebidos",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            RequirePasscode: true,
            Passcode: null,
            AllowMultiple: true,
            MaxFiles: 5,
            MaxFileSizeBytes: 10_000_000,
            MaxTotalSizeBytes: 50_000_000,
            AllowedExtensions: null,
            AllowedMimeTypes: null,
            FileRetentionDays: 30,
            NotifyOnUpload: true,
            RecipientEmail: "fornecedor@empresa.com.br",
            NotifyByEmail: false,
            PasscodeMode: FileLinkPasscodeMode.EmailOtp), "admin");

        var uploadOtp = await linkService.RequestUploadOtpAsync(upload.ShortCode, "fornecedor@empresa.com.br", "2.2.2.2", "ua");
        Assert.That(uploadOtp.Sent, Is.True);
        var uploadCodeMatch = System.Text.RegularExpressions.Regex.Match(emailSender.SentMessages[2].TextBody ?? "", @"\b(\d{6})\b");
        Assert.That(uploadCodeMatch.Success, Is.True);

        var entity = await db.FileUploadLinks.FirstAsync(l => l.Id == upload.Id);
        entity.OtpExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var expiredVerify = await linkService.VerifyUploadPasscodeAsync(
            upload.ShortCode, uploadCodeMatch.Groups[1].Value, "2.2.2.2", "ua", email: "fornecedor@empresa.com.br");
        Assert.That(expiredVerify.Valid, Is.False);
        Assert.That(expiredVerify.Error, Does.Contain("expirado"));
    }

    [Test]
    public async Task FileLinkService_OtpSendFailure_DoesNotTriggerCooldown_AndUpdateEnforcesPasscodeConsistency()
    {
        await using var db = CreateDb();
        var file = MakeFile("contrato", FileScope.Global, null, null, FileVisibility.Private);
        db.ManagedFiles.Add(file);
        await db.SaveChangesAsync();

        var storage = new InMemoryStubStorage();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "test-secret-key-for-otp-failure-tests-12345"
        }).Build();
        var emailSender = new StubEmailSender { ShouldFail = true };
        var emailResolver = new StubEmailSettingsResolver();
        var templateRenderer = new Discovery.Infrastructure.Services.Email.EmailTemplateRenderer();

        var linkService = new FileLinkService(
            db,
            new StubStorageFactory(storage),
            config,
            NullLogger<FileLinkService>.Instance,
            notificationService: null,
            emailSender: emailSender,
            emailSettingsResolver: emailResolver,
            emailTemplateRenderer: templateRenderer);

        var share = await linkService.CreateShareLinkAsync(new CreateShareLinkRequest(
            Title: "Contrato OTP",
            Message: null,
            ClientId: null,
            SiteId: null,
            FileIds: [file.Id],
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            RequirePasscode: true,
            Passcode: null,
            MaxDownloads: null,
            RecipientEmail: "cliente@empresa.com.br",
            NotifyByEmail: false,
            PasscodeMode: FileLinkPasscodeMode.EmailOtp), "admin");

        // 1. Falha no envio SMTP não deve acionar cooldown de 60s
        var firstAttempt = await linkService.RequestShareOtpAsync(share.ShortCode, "cliente@empresa.com.br", "1.1.1.1", "ua");
        Assert.That(firstAttempt.Sent, Is.False);
        Assert.That(firstAttempt.ResendAfterSeconds, Is.Zero);

        // 2. Recuperado o SMTP, nova tentativa imediata deve funcionar
        emailSender.ShouldFail = false;
        var secondAttempt = await linkService.RequestShareOtpAsync(share.ShortCode, "cliente@empresa.com.br", "1.1.1.1", "ua");
        Assert.That(secondAttempt.Sent, Is.True);

        // 3. Mudar de EmailOtp para StaticPasscode sem informar Passcode deve falhar
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.UpdateShareLinkAsync(
                share.Id,
                new UpdateShareLinkRequest(PasscodeMode: FileLinkPasscodeMode.StaticPasscode),
                "admin"));
    }

    [Test]
    public async Task SendUploadLinkEmail_SendsAndPersistsOverride_AndRejectsInvalidStates()
    {
        await using var db = CreateDb();
        var storage = new InMemoryStubStorage();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "test-secret-key-for-send-email-tests-12345"
        }).Build();
        var emailSender = new StubEmailSender();
        var emailResolver = new StubEmailSettingsResolver();
        var templateRenderer = new Discovery.Infrastructure.Services.Email.EmailTemplateRenderer();

        var linkService = new FileLinkService(
            db,
            new StubStorageFactory(storage),
            config,
            NullLogger<FileLinkService>.Instance,
            notificationService: null,
            emailSender: emailSender,
            emailSettingsResolver: emailResolver,
            emailTemplateRenderer: templateRenderer);

        var upload = await linkService.CreateUploadLinkAsync(new CreateUploadLinkRequest(
            Title: "Logs do Chamado",
            Description: "Enviar logs",
            ClientId: null,
            SiteId: null,
            TargetFolderPath: "/recebidos",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(2),
            RequirePasscode: false,
            Passcode: null,
            AllowMultiple: true,
            MaxFiles: 5,
            MaxFileSizeBytes: 10_000_000,
            MaxTotalSizeBytes: 50_000_000,
            AllowedExtensions: null,
            AllowedMimeTypes: null,
            FileRetentionDays: 30,
            NotifyOnUpload: true,
            RecipientEmail: "inicial@empresa.com.br",
            NotifyByEmail: false), "admin");

        // 1. Envia para o e-mail ja cadastrado
        var firstSend = await linkService.SendUploadLinkEmailAsync(upload.Id, null, "admin", "https://rmm.local");
        Assert.Multiple(() =>
        {
            Assert.That(firstSend.Sent, Is.True);
            Assert.That(firstSend.RecipientEmail, Is.EqualTo("inicial@empresa.com.br"));
            Assert.That(emailSender.SentMessages, Has.Count.EqualTo(1));
            Assert.That(emailSender.SentMessages[0].To, Is.EqualTo("inicial@empresa.com.br"));
            Assert.That(emailSender.SentMessages[0].TextBody, Does.Contain($"https://rmm.local/download/upload/{upload.ShortCode}"));
        });

        var sentLog = await db.FileAccessLogs.FirstOrDefaultAsync(l => l.UploadLinkId == upload.Id && l.EventType == "upload_link_email_sent");
        Assert.That(sentLog, Is.Not.Null);

        // 2. Override atualiza RecipientEmail e envia para o novo endereco
        var overrideSend = await linkService.SendUploadLinkEmailAsync(upload.Id, "novo@empresa.com.br", "admin", "https://rmm.local");
        var entity = await db.FileUploadLinks.FirstAsync(l => l.Id == upload.Id);
        Assert.Multiple(() =>
        {
            Assert.That(overrideSend.Sent, Is.True);
            Assert.That(overrideSend.RecipientEmail, Is.EqualTo("novo@empresa.com.br"));
            Assert.That(entity.RecipientEmail, Is.EqualTo("novo@empresa.com.br"));
            Assert.That(emailSender.SentMessages, Has.Count.EqualTo(2));
            Assert.That(emailSender.SentMessages[1].To, Is.EqualTo("novo@empresa.com.br"));
        });

        // 3. Link desativado rejeita envio
        await linkService.SetUploadLinkDisabledAsync(upload.Id, true, "admin");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.SendUploadLinkEmailAsync(upload.Id, null, "admin"));

        // 4. Link expirado rejeita envio
        await linkService.SetUploadLinkDisabledAsync(upload.Id, false, "admin");
        entity.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.SendUploadLinkEmailAsync(upload.Id, null, "admin"));

        // 5. Link revogado rejeita envio
        entity.ExpiresAtUtc = DateTime.UtcNow.AddDays(1);
        await db.SaveChangesAsync();
        await linkService.RevokeUploadLinkAsync(upload.Id, "admin");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await linkService.SendUploadLinkEmailAsync(upload.Id, null, "admin"));
    }

    private sealed class StubEmailSender : IEmailSender
    {
        public bool ShouldFail { get; set; }
        public List<EmailMessage> SentMessages { get; } = [];

        public Task<EmailSendResult> SendAsync(EmailMessage message, EmailSettings settings, CancellationToken ct = default)
        {
            if (ShouldFail)
                return Task.FromResult(new EmailSendResult(false, "smtp", null, "SMTP indisponível", true));

            SentMessages.Add(message);
            return Task.FromResult(new EmailSendResult(true, "smtp", "<test@local>", null, false));
        }
    }

    private sealed class StubEmailSettingsResolver : IEmailSettingsResolver
    {
        private static readonly EmailSettings Active = EmailSettings.Default with
        {
            Enabled = true,
            Host = "smtp.local",
            Port = 587,
            FromAddress = "no-reply@local.test"
        };

        public Task<EmailSettings> ResolveServerAsync(CancellationToken ct = default) => Task.FromResult(Active);
        public Task<EmailSettings> ResolveForClientAsync(Guid clientId, CancellationToken ct = default) => Task.FromResult(Active);
        public Task<EmailSettings> ResolveForSiteAsync(Guid siteId, CancellationToken ct = default) => Task.FromResult(Active);
    }

    private static ManagedFile MakeFile(string name, FileScope scope, Guid? clientId, Guid? siteId, FileVisibility vis) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        FileName = name + ".bin",
        Scope = scope,
        ClientId = clientId,
        SiteId = siteId,
        Visibility = vis,
        StorageObjectKey = $"file-hub/test/{Guid.NewGuid():N}/{name}.bin",
        StorageBucket = "test",
        ContentType = "application/octet-stream",
        SizeBytes = 1024,
        IsActive = true
    };

    private sealed class StubStorageFactory(IObjectStorageService storage) : IObjectStorageProviderFactory
    {
        public IObjectStorageService CreateObjectStorageService() => storage;
        public Task<IObjectStorageService> CreateObjectStorageServiceAsync(CancellationToken cancellationToken = default) => Task.FromResult(storage);
        public Task<List<string>> ValidateConfigurationAsync() => Task.FromResult(new List<string>());
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ObjectStorageTestResult(true, true, true, [], 0));
    }

    private sealed class InMemoryStubStorage : IObjectStorageService
    {
        public long NextMetadataSizeBytes { get; set; } = 1024;
        public List<string> DeletedKeys { get; } = [];

        public Task<StorageObject> UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Stream> DownloadAsync(string objectKey, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DownloadToAsync(string objectKey, Stream destination, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default) { DeletedKeys.Add(objectKey); return Task.CompletedTask; }
        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> GetPresignedDownloadUrlAsync(string objectKey, int ttlHours, CancellationToken cancellationToken = default) => Task.FromResult($"https://s3.local/{objectKey}");
        public Task<string> GetPresignedDownloadUrlAsync(string objectKey, TimeSpan ttl, string? downloadFileName, string? responseContentType = null, CancellationToken cancellationToken = default)
            => Task.FromResult($"https://s3.local/{objectKey}?disp={Uri.EscapeDataString(downloadFileName ?? string.Empty)}");
        public Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, CancellationToken cancellationToken = default) => Task.FromResult($"https://s3.local/put/{objectKey}");
        public Task<string> GetPresignedUploadUrlAsync(string objectKey, int ttlMinutes, string contentType, long? contentLengthBytes, CancellationToken cancellationToken = default) => Task.FromResult($"https://s3.local/put/{objectKey}");
        public Task<StorageObject?> GetMetadataAsync(string objectKey, CancellationToken cancellationToken = default)
            => Task.FromResult<StorageObject?>(new StorageObject { ObjectKey = objectKey, Bucket = "test", SizeBytes = NextMetadataSizeBytes, ContentType = "application/zip" });
        public Task<ObjectStorageTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ObjectStorageTestResult(true, true, true, [], 0));
    }
}
