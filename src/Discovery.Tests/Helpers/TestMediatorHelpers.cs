using System.Reflection;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Discovery.Tests.Helpers;

internal static class TestMediatorServiceCollectionExtensions
{
    /// <summary>
    /// Remove todos os IPipelineBehavior registrados pelo Mediator.SourceGenerator de
    /// Discovery.Api, útil em testes unitários que não registram DbContext/AuditService.
    /// </summary>
    public static IServiceCollection RemoveAllPipelineBehaviors(this IServiceCollection services)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var st = services[i].ServiceType;
            if (st.IsGenericType && st.GetGenericTypeDefinition() == typeof(IPipelineBehavior<,>))
            {
                services.RemoveAt(i);
            }
        }
        return services;
    }

    /// <summary>
    /// Mantém apenas o behavior aberto especificado (ex.: typeof(TransactionBehavior&lt;,&gt;))
    /// dentre os IPipelineBehavior registrados pelo source generator.
    /// </summary>
    public static IServiceCollection KeepOnlyPipelineBehavior(this IServiceCollection services, Type openBehaviorType)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var st = services[i].ServiceType;
            if (!st.IsGenericType || st.GetGenericTypeDefinition() != typeof(IPipelineBehavior<,>))
                continue;

            var impl = services[i].ImplementationType;
            var matches = impl is not null &&
                          (impl == openBehaviorType ||
                           (impl.IsGenericType && impl.GetGenericTypeDefinition() == openBehaviorType));
            if (!matches)
                services.RemoveAt(i);
        }
        return services;
    }

    /// <summary>
    /// Registra todos os IRequestHandler&lt;,&gt; definidos em um tipo/assembly de teste
    /// (ex.: handlers private nested usados apenas pelo teste) para uso com DynamicTestMediator.
    /// </summary>
    public static IServiceCollection AddTestRequestHandlersFromType(this IServiceCollection services, Type containerType)
    {
        foreach (var nested in containerType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (nested.IsAbstract || nested.IsInterface)
                continue;

            foreach (var iface in nested.GetInterfaces())
            {
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IRequestHandler<,>))
                {
                    services.AddScoped(iface, nested);
                }
            }
        }
        return services;
    }
}

/// <summary>
/// IMediator dinâmico leve para testes que definem commands/handlers privados no próprio
/// projeto de teste (fora do escopo de compilação do Mediator.SourceGenerator de Discovery.Api).
/// </summary>
internal sealed class DynamicTestMediator(IServiceProvider sp) : IMediator
{
    private static readonly MethodInfo DispatchMethod =
        typeof(DynamicTestMediator).GetMethod(nameof(DispatchTypedAsync), BindingFlags.Instance | BindingFlags.NonPublic)!;

    public ValueTask<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        var method = DispatchMethod.MakeGenericMethod(request.GetType(), typeof(TResponse));
        return (ValueTask<TResponse>)method.Invoke(this, [request, cancellationToken])!;
    }

    public ValueTask<TResponse> Send<TResponse>(Mediator.ICommand<TResponse> command, CancellationToken cancellationToken = default)
        => Send((IRequest<TResponse>)command, cancellationToken);

    public ValueTask<TResponse> Send<TResponse>(Mediator.IQuery<TResponse> query, CancellationToken cancellationToken = default)
        => Send((IRequest<TResponse>)query, cancellationToken);

    public ValueTask<object?> Send(object message, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamCommand<TResponse> command, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamQuery<TResponse> query, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public IAsyncEnumerable<object?> CreateStream(object message, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public ValueTask Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification => ValueTask.CompletedTask;

    public ValueTask Publish(object notification, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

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
