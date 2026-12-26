using System.Reflection;
using Discovery.Core.Cqrs;
using Discovery.Core.Entities;
using Discovery.Infrastructure.Cqrs.Behaviors;
using Discovery.Infrastructure.Data;
using Discovery.IntegrationTests.Fixtures;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Discovery.IntegrationTests;

[TestFixture]
[Category("Integration")]
[Category("PostgreSQL")]
public sealed class PostgresTransactionBehaviorTests
{
    private DiscoveryPostgresWebApplicationFactory? _factory;

    [OneTimeSetUp]
    public async Task OneTimeSetUpAsync()
    {
        await PostgresContainerFixture.EnsureAvailableOrIgnoreAsync();
        _factory = await DiscoveryPostgresWebApplicationFactory.CreateAsync(
            "txbehavior",
            services =>
            {
                services.AddTransient<IRequestHandler<SaveThenFailPgCommand, Result<VoidResult>>, SaveThenFailPgCommandHandler>();
                services.AddTransient<IRequestHandler<OuterWithNestedFailurePgCommand, Result<VoidResult>>, OuterWithNestedFailurePgCommandHandler>();
                services.AddTransient<IRequestHandler<NestedSuccessThenOuterFailPgCommand, Result<VoidResult>>, NestedSuccessThenOuterFailPgCommandHandler>();
                services.AddTransient<IRequestHandler<NestedSaveThenFailPgCommand, Result<VoidResult>>, NestedSaveThenFailPgCommandHandler>();
                services.AddTransient<IRequestHandler<NestedSaveAndSucceedPgCommand, Result<VoidResult>>, NestedSaveAndSucceedPgCommandHandler>();
                services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TransactionBehavior<,>));
                services.Replace(ServiceDescriptor.Scoped<IMediator, DynamicPgTestMediator>());
            });
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDownAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    [Test]
    public async Task TransactionBehavior_WhenCommandReturnsResultFailure_RollsBackRealPostgresWrites()
    {
        var savedId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();

        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();

            var result = await mediator.Send(new SaveThenFailPgCommand(savedId, pendingId));

            Assert.That(result.IsFailure, Is.True);
            Assert.That(db.Database.CurrentTransaction, Is.Null);
            Assert.That(db.ChangeTracker.Entries(), Is.Empty);
        }

        await using (var verifyScope = _factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
            var count = await verifyDb.Clients.AsNoTracking()
                .CountAsync(c => c.Id == savedId || c.Id == pendingId);
            Assert.That(count, Is.EqualTo(0), "Real PostgreSQL transaction must roll back intermediate SaveChangesAsync when Result.IsFailure.");
        }
    }

    [Test]
    public async Task TransactionBehavior_NestedFailureSavepoint_RollsBackInnerWhilePreservingOuterOnRealPostgres()
    {
        var outerId = Guid.NewGuid();
        var innerId = Guid.NewGuid();

        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();

            var result = await mediator.Send(new OuterWithNestedFailurePgCommand(outerId, innerId));

            Assert.That(result.IsSuccess, Is.True);
            Assert.That(db.Database.CurrentTransaction, Is.Null);
        }

        await using (var verifyScope = _factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
            var outerExists = await verifyDb.Clients.AsNoTracking().AnyAsync(c => c.Id == outerId);
            var innerExists = await verifyDb.Clients.AsNoTracking().AnyAsync(c => c.Id == innerId);

            Assert.That(outerExists, Is.True, "Outer PostgreSQL transaction must commit when outer command succeeds.");
            Assert.That(innerExists, Is.False, "Nested savepoint must roll back inner writes when nested command returns Result.Failure.");
        }
    }

    [Test]
    public async Task TransactionBehavior_NestedSuccessThenOuterFailure_RollsBackBothOnRealPostgres()
    {
        var outerId = Guid.NewGuid();
        var innerId = Guid.NewGuid();

        await using (var scope = _factory!.Services.CreateAsyncScope())
        {
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var result = await mediator.Send(new NestedSuccessThenOuterFailPgCommand(outerId, innerId));
            Assert.That(result.IsFailure, Is.True);
        }

        await using (var verifyScope = _factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
            var count = await verifyDb.Clients.AsNoTracking()
                .CountAsync(c => c.Id == outerId || c.Id == innerId);
            Assert.That(count, Is.EqualTo(0), "Outer rollback must undo released nested savepoint writes in PostgreSQL.");
        }
    }

    public sealed record SaveThenFailPgCommand(Guid SavedId, Guid PendingId) : Discovery.Core.Cqrs.ICommand<Result<VoidResult>>;
    public sealed record OuterWithNestedFailurePgCommand(Guid OuterId, Guid InnerId) : Discovery.Core.Cqrs.ICommand<Result<VoidResult>>;
    public sealed record NestedSuccessThenOuterFailPgCommand(Guid OuterId, Guid InnerId) : Discovery.Core.Cqrs.ICommand<Result<VoidResult>>;
    public sealed record NestedSaveThenFailPgCommand(Guid InnerId) : Discovery.Core.Cqrs.ICommand<Result<VoidResult>>;
    public sealed record NestedSaveAndSucceedPgCommand(Guid InnerId) : Discovery.Core.Cqrs.ICommand<Result<VoidResult>>;

    private sealed class DynamicPgTestMediator(IServiceProvider sp) : IMediator
    {
        private static readonly MethodInfo DispatchMethod =
            typeof(DynamicPgTestMediator).GetMethod(nameof(DispatchTypedAsync), BindingFlags.Instance | BindingFlags.NonPublic)!;

        public ValueTask<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
            => (ValueTask<TResponse>)DispatchMethod.MakeGenericMethod(request.GetType(), typeof(TResponse))
                .Invoke(this, [request, cancellationToken])!;
        public ValueTask<TResponse> Send<TResponse>(Mediator.ICommand<TResponse> command, CancellationToken cancellationToken = default)
            => Send((IRequest<TResponse>)command, cancellationToken);
        public ValueTask<TResponse> Send<TResponse>(Mediator.IQuery<TResponse> query, CancellationToken cancellationToken = default)
            => Send((IRequest<TResponse>)query, cancellationToken);
        public ValueTask<object?> Send(object message, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamCommand<TResponse> command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamQuery<TResponse> query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object message, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => ValueTask.CompletedTask;
        public ValueTask Publish(object notification, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        private ValueTask<TResponse> DispatchTypedAsync<TRequest, TResponse>(TRequest request, CancellationToken ct)
            where TRequest : IRequest<TResponse>
        {
            var handler = sp.GetRequiredService<IRequestHandler<TRequest, TResponse>>();
            var behaviors = sp.GetServices<IPipelineBehavior<TRequest, TResponse>>().ToArray();
            MessageHandlerDelegate<TRequest, TResponse> next = (req, token) => handler.Handle(req, token);
            for (var i = behaviors.Length - 1; i >= 0; i--)
            {
                var behavior = behaviors[i];
                var currentNext = next;
                next = (req, token) => behavior.Handle(req, currentNext, token);
            }
            return next(request, ct);
        }
    }

    private sealed class SaveThenFailPgCommandHandler(DiscoveryDbContext db)
        : IRequestHandler<SaveThenFailPgCommand, Result<VoidResult>>
    {
        public async ValueTask<Result<VoidResult>> Handle(SaveThenFailPgCommand request, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            db.Clients.Add(new Client { Id = request.SavedId, Name = $"PG-Saved-{request.SavedId:N}", IsActive = true, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync(ct);

            db.Clients.Add(new Client { Id = request.PendingId, Name = $"PG-Pending-{request.PendingId:N}", IsActive = true, CreatedAt = now, UpdatedAt = now });
            return Result<VoidResult>.Failure(Error.Validation("test", "Simulated business failure after SaveChangesAsync."));
        }
    }

    private sealed class OuterWithNestedFailurePgCommandHandler(DiscoveryDbContext db, IMediator mediator)
        : IRequestHandler<OuterWithNestedFailurePgCommand, Result<VoidResult>>
    {
        public async ValueTask<Result<VoidResult>> Handle(OuterWithNestedFailurePgCommand request, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            db.Clients.Add(new Client { Id = request.OuterId, Name = $"PG-Outer-{request.OuterId:N}", IsActive = true, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync(ct);

            var nestedResult = await mediator.Send(new NestedSaveThenFailPgCommand(request.InnerId), ct);
            Assert.That(nestedResult.IsFailure, Is.True);

            return Result<VoidResult>.Success(VoidResult.Value);
        }
    }

    private sealed class NestedSuccessThenOuterFailPgCommandHandler(DiscoveryDbContext db, IMediator mediator)
        : IRequestHandler<NestedSuccessThenOuterFailPgCommand, Result<VoidResult>>
    {
        public async ValueTask<Result<VoidResult>> Handle(NestedSuccessThenOuterFailPgCommand request, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            db.Clients.Add(new Client { Id = request.OuterId, Name = $"PG-OuterFail-{request.OuterId:N}", IsActive = true, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync(ct);

            var nestedResult = await mediator.Send(new NestedSaveAndSucceedPgCommand(request.InnerId), ct);
            Assert.That(nestedResult.IsSuccess, Is.True);

            return Result<VoidResult>.Failure(Error.Validation("test", "Outer failure rolls back released savepoint too."));
        }
    }

    private sealed class NestedSaveThenFailPgCommandHandler(DiscoveryDbContext db)
        : IRequestHandler<NestedSaveThenFailPgCommand, Result<VoidResult>>
    {
        public async ValueTask<Result<VoidResult>> Handle(NestedSaveThenFailPgCommand request, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            db.Clients.Add(new Client { Id = request.InnerId, Name = $"PG-InnerFail-{request.InnerId:N}", IsActive = true, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync(ct);
            return Result<VoidResult>.Failure(Error.Validation("test", "Nested savepoint failure."));
        }
    }

    private sealed class NestedSaveAndSucceedPgCommandHandler(DiscoveryDbContext db)
        : IRequestHandler<NestedSaveAndSucceedPgCommand, Result<VoidResult>>
    {
        public async ValueTask<Result<VoidResult>> Handle(NestedSaveAndSucceedPgCommand request, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            db.Clients.Add(new Client { Id = request.InnerId, Name = $"PG-InnerOk-{request.InnerId:N}", IsActive = true, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync(ct);
            return Result<VoidResult>.Success(VoidResult.Value);
        }
    }
}
