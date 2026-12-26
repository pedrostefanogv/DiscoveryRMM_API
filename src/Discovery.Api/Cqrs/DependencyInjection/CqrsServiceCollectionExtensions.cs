using Discovery.Infrastructure.Cqrs.Behaviors;
using Mediator;

namespace Discovery.Api.Cqrs.DependencyInjection;

/// <summary>
/// Registers Mediator (source generator, MIT) and CQRS pipeline behaviors.
/// </summary>
public static class CqrsServiceCollectionExtensions
{
    /// <summary>
    /// Adds CQRS infrastructure to the service collection:
    /// - Mediator with source-generated handler registration
    /// - Pipeline behaviors (logging, performance, validation, identity audit, transaction)
    /// </summary>
    public static IServiceCollection AddDiscoveryCqrs(this IServiceCollection services)
    {
        services.AddMediator(options =>
        {
            options.ServiceLifetime = ServiceLifetime.Scoped;
            options.Assemblies =
            [
                typeof(Discovery.Core.Cqrs.VoidResult).Assembly,
                typeof(Discovery.Infrastructure.Cqrs.Behaviors.LoggingBehavior<,>).Assembly,
                typeof(Program).Assembly
            ];
            options.PipelineBehaviors =
            [
                typeof(LoggingBehavior<,>),
                typeof(PerformanceBehavior<,>),
                typeof(ValidationBehavior<,>),
                typeof(IdentityAuditBehavior<,>),
                typeof(TransactionBehavior<,>)
            ];
        });

        return services;
    }
}