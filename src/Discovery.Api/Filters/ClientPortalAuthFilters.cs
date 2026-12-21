using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Discovery.Api.Filters;

/// <summary>
/// Garante que a requisição possui uma sessão válida de usuário do Portal (ClientUser).
/// Deve ser combinado com [AllowAnonymous] nos controllers de Portal para ignorar
/// o filtro global RequireUserAuthAttribute (exclusivo de técnicos).
/// Por padrão rejeita sessões "ad_agent_asserted" no Portal Web externo.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequireClientUserAuthAttribute : Attribute, IFilterFactory
{
    public bool AllowAdAgentAsserted { get; set; }
    public bool IsReusable => false;

    public IFilterMetadata CreateInstance(IServiceProvider serviceProvider)
        => new RequireClientUserAuthFilter(AllowAdAgentAsserted);
}

internal sealed class RequireClientUserAuthFilter(bool allowAdAgentAsserted) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var items = context.HttpContext.Items;

        if (items["ClientUserId"] is not Guid clientUserId || clientUserId == Guid.Empty
            || items["ClientUserClientId"] is not Guid clientId || clientId == Guid.Empty)
        {
            context.Result = new UnauthorizedObjectResult(new
            {
                code = "portal_auth_required",
                message = "Autenticação de usuário do portal necessária."
            });
            return;
        }

        if (!allowAdAgentAsserted
            && string.Equals(items["ClientUserAuthMethod"] as string, "ad_agent_asserted", StringComparison.OrdinalIgnoreCase))
        {
            context.Result = new ObjectResult(new
            {
                code = "ad_agent_asserted_web_forbidden",
                message = "Sessões assistidas pelo agente não podem acessar o portal web externo."
            })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        await next();
    }
}
