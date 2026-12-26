using Discovery.Core.Configuration;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using LogLevelEnum = Discovery.Core.Enums.LogLevel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net;
using System.Text.Json;

namespace Discovery.Api.Middleware;

/// <summary>
/// Middleware de tratamento global de exceções
/// Registra automaticamente exceções não tratadas como logs
/// </summary>
public class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;

    public ExceptionHandlingMiddleware(
        RequestDelegate next,
        ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        ILoggingService loggingService,
        IOptionsMonitor<AutomaticLoggingOptions> options)
    {
        try
        {
            await _next(context);

            // Também captura erros HTTP que não lançam exceção
            if (context.Response.StatusCode >= 400)
            {
                await LogHttpError(context, loggingService, options);
            }
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex, loggingService, options);
        }
    }

    /// <summary>
    /// Trata uma exceção não capturada
    /// </summary>
    private static async Task HandleExceptionAsync(
        HttpContext context,
        Exception exception,
        ILoggingService loggingService,
        IOptionsMonitor<AutomaticLoggingOptions> options)
    {
        var loggingOptions = options.CurrentValue;

        // O status HTTP deve ser calculado ANTES de qualquer ramo de logging:
        // sem isso, com AutomaticLogging:Enabled=false toda exceção (404/400/401)
        // virava 500 genérico porque este ramo respondia fixo 500 e retornava
        // antes de DetermineStatusCode.
        var statusCode = DetermineStatusCode(exception);

        if (!loggingOptions.Enabled || !loggingOptions.LogExceptions)
        {
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(new { error = GenericErrorLabel(statusCode) });
            return;
        }

        // Desconexão normal do cliente (browser fechou aba / navegou / cancelou requisição):
        // não registra como erro não tratado no banco.
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted)
                context.Response.StatusCode = 499;
            return;
        }

        // Extrai contexto da requisição
        ExtractContextFromRequest(context, out var agentId, out var siteId, out var clientId);

        // Determina o nível de log baseado no tipo de exceção
        var logLevel = DetermineLogLevel(exception);
        var message = $"Exceção não tratada: {exception.GetType().Name}";

        // Registra a exceção respeitando o nível determinado (ex.: OperationCanceledException = Warn)
        try
        {
            // Extrai headers e informações da requisição
            var userAgent = context.Request.Headers["User-Agent"].FirstOrDefault() ?? "Unknown";
            var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "Unknown";
            var contentType = context.Request.Headers["Content-Type"].FirstOrDefault() ?? "N/A";

            var exceptionData = new
            {
                ExceptionType = exception.GetType().Name,
                Message = exception.Message,
                StackTrace = exception.StackTrace?.Split(Environment.NewLine).Take(10),
                InnerException = exception.InnerException?.Message,
                RequestInfo = new
                {
                    Method = context.Request.Method,
                    Path = context.Request.Path.Value,
                    QueryString = SanitizeQueryString(context.Request.QueryString.ToString()),
                    ClientIp = clientIp,
                    UserAgent = userAgent,
                    ContentType = contentType,
                    TraceId = context.TraceIdentifier
                },
                ResponseInfo = new
                {
                    StatusCode = statusCode,
                    Timestamp = DateTime.UtcNow
                }
            };

            if (logLevel >= LogLevelEnum.Error)
            {
                await loggingService.LogExceptionAsync(
                    exception,
                    LogType.System,
                    LogSource.Api,
                    message,
                    exceptionData,
                    agentId,
                    siteId,
                    clientId);
            }
            else
            {
                await loggingService.LogAsync(
                    logLevel,
                    LogType.System,
                    LogSource.Api,
                    message,
                    exceptionData,
                    agentId,
                    siteId,
                    clientId);
            }
        }
        catch (Exception logEx)
        {
            // Se falhar o logging, apenas registra no ILogger
            Console.WriteLine($"Erro ao registrar exceção: {logEx.Message}");
        }

        // Define a resposta HTTP
        context.Response.ContentType = "application/json";
        context.Response.StatusCode = statusCode;

        // 4xx de regra de negócio (InvalidOperationException/ArgumentException):
        // além do rótulo genérico, devolve a MENSAGEM. Sem isso o usuário via
        // apenas "Requisição inválida" e não sabia se era estado inexistente,
        // transição não cadastrada ou outro problema.
        var isBadRequest = statusCode == StatusCodes.Status400BadRequest
            && exception is InvalidOperationException or ArgumentException;
        var detail = isBadRequest && !string.IsNullOrWhiteSpace(exception.Message)
            ? exception.Message
            : null;

        var response = new
        {
            error = GenericErrorLabel(statusCode),
            message = detail,
            timestamp = DateTime.UtcNow,
            traceId = context.TraceIdentifier
        };

        await context.Response.WriteAsJsonAsync(response);
    }

    /// <summary>
    /// Registra erros HTTP que não lançam exceção (4xx, 5xx de métodos)
    /// </summary>
    private static async Task LogHttpError(
        HttpContext context,
        ILoggingService loggingService,
        IOptionsMonitor<AutomaticLoggingOptions> options)
    {
        var loggingOptions = options.CurrentValue;

        if (!loggingOptions.Enabled || !loggingOptions.LogBusinessEvents)
        {
            return;
        }

        // Extrai contexto
        ExtractContextFromRequest(context, out var agentId, out var siteId, out var clientId);

        var pathValue = context.Request.Path.Value ?? string.Empty;
        // 404 esperado em descoberta de domínio de portal (console principal não é portal)
        // ou consulta de decisão de triagem IA ainda inexistente para o chamado.
        if (context.Response.StatusCode == StatusCodes.Status404NotFound &&
            (pathValue.Equals("/api/v1/portal-auth/discover", StringComparison.OrdinalIgnoreCase) ||
             (pathValue.StartsWith("/api/v1/tickets/assignment/", StringComparison.OrdinalIgnoreCase) &&
              pathValue.EndsWith("/decision", StringComparison.OrdinalIgnoreCase))))
        {
            return;
        }
        // 401 rotineiro pré-refresh em rotas de bootstrap/polling do console
        if (context.Response.StatusCode == StatusCodes.Status401Unauthorized &&
            (pathValue.Equals("/api/v1/push", StringComparison.OrdinalIgnoreCase) ||
             pathValue.Equals("/api/v1/users/me", StringComparison.OrdinalIgnoreCase) ||
             pathValue.Equals("/api/v1/notifications", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var logLevel = context.Response.StatusCode switch
        {
            >= 400 and < 500 => LogLevelEnum.Warn,
            >= 500 => LogLevelEnum.Error,
            _ => LogLevelEnum.Info
        };

        var message = $"Erro HTTP {context.Response.StatusCode}: {context.Request.Path}";
        
        // Extrai headers importantes
        var userAgent = context.Request.Headers["User-Agent"].FirstOrDefault() ?? "Unknown";
        var contentType = context.Request.Headers["Content-Type"].FirstOrDefault() ?? "N/A";
        var accept = context.Request.Headers["Accept"].FirstOrDefault() ?? "N/A";
        
        // Obtém IP do cliente
        var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "Unknown";
        
        var data = new
        {
            StatusCode = context.Response.StatusCode,
            Method = context.Request.Method,
            Path = context.Request.Path.Value,
            QueryString = SanitizeQueryString(context.Request.QueryString.ToString()),
            ClientIp = clientIp,
            UserAgent = userAgent,
            ContentType = contentType,
            Accept = accept,
            Timestamp = DateTime.UtcNow,
            TraceId = context.TraceIdentifier,
            RequestHeaders = new
            {
                Authorization = context.Request.Headers.ContainsKey("Authorization") ? "[PRESENT]" : "N/A",
                ContentType = contentType,
                UserAgent = userAgent
            }
        };

        try
        {
            await loggingService.LogAsync(
                logLevel,
                LogType.System,
                LogSource.Api,
                message,
                data,
                agentId,
                siteId,
                clientId);
        }
        catch
        {
            // Log error silently
        }
    }

    /// <summary>
    /// Extrai AgentId, SiteId, ClientId do contexto da requisição
    /// Definidos pelo middleware de autenticação
    /// </summary>
    private static void ExtractContextFromRequest(
        HttpContext context,
        out string? agentId,
        out string? siteId,
        out string? clientId)
    {
        agentId = null;
        siteId = null;
        clientId = null;

        // Tenta extrair do context.Items (setado por AgentAuthMiddleware)
        if (context.Items.TryGetValue("AgentId", out var agent))
        {
            agentId = agent?.ToString();
        }

        if (context.Items.TryGetValue("SiteId", out var site))
        {
            siteId = site?.ToString();
        }

        if (context.Items.TryGetValue("ClientId", out var client))
        {
            clientId = client?.ToString();
        }

        // Fallback: tenta extrair de query string se não estiver no context
        if (string.IsNullOrEmpty(agentId))
        {
            agentId = context.Request.Query["agentId"].FirstOrDefault();
        }

        if (string.IsNullOrEmpty(siteId))
        {
            siteId = context.Request.Query["siteId"].FirstOrDefault();
        }

        if (string.IsNullOrEmpty(clientId))
        {
            clientId = context.Request.Query["clientId"].FirstOrDefault();
        }
    }

    /// <summary>
    /// Determina o nível de log baseado no tipo de exceção
    /// </summary>
    private static LogLevelEnum DetermineLogLevel(Exception exception)
    {
        return exception switch
        {
            ArgumentException or ArgumentNullException or InvalidOperationException => LogLevelEnum.Warn,
            Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException => LogLevelEnum.Warn,
            TimeoutException or OperationCanceledException => LogLevelEnum.Warn,
            _ => LogLevelEnum.Error
        };
    }

    /// <summary>
    /// Determina o código HTTP baseado no tipo de exceção
    /// </summary>
    private static string GenericErrorLabel(int statusCode)
    {
        return statusCode switch
        {
            StatusCodes.Status400BadRequest => "Requisição inválida",
            StatusCodes.Status401Unauthorized => "Não autorizado",
            StatusCodes.Status403Forbidden => "Acesso proibido",
            StatusCodes.Status404NotFound => "Recurso não encontrado",
            StatusCodes.Status409Conflict => "Conflito com recurso existente",
            StatusCodes.Status503ServiceUnavailable => "Serviço indisponível",
            _ => "Erro interno do servidor"
        };
    }

    private static int DetermineStatusCode(Exception exception)
    {
        return exception switch
        {
            KeyNotFoundException
                => StatusCodes.Status404NotFound,
            Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException
                => StatusCodes.Status409Conflict,
            ArgumentException or ArgumentNullException or InvalidOperationException 
                => StatusCodes.Status400BadRequest,
            UnauthorizedAccessException
                => StatusCodes.Status401Unauthorized,
            TimeoutException 
                => StatusCodes.Status503ServiceUnavailable,
            OperationCanceledException 
                => StatusCodes.Status408RequestTimeout,
            _ => StatusCodes.Status500InternalServerError
        };
    }

    private static readonly string[] SensitiveQueryParams = ["access_token", "token", "api_key", "apikey", "secret", "password", "key"];

    /// <summary>
    /// Mascara parâmetros sensíveis na query string para evitar log de credenciais.
    /// </summary>
    private static string SanitizeQueryString(string queryString)
    {
        if (string.IsNullOrWhiteSpace(queryString))
            return string.Empty;

        var sanitized = queryString;
        foreach (var param in SensitiveQueryParams)
        {
            // Match param=value (case-insensitive) and replace value with [REDACTED]
            sanitized = System.Text.RegularExpressions.Regex.Replace(
                sanitized,
                $@"([?&]{System.Text.RegularExpressions.Regex.Escape(param)}=)([^&]*)",
                $"$1[REDACTED]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        return sanitized;
    }
}