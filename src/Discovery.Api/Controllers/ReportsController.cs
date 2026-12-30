using Discovery.Api.Filters;
using Discovery.Core.Cqrs.Reports.Queries;
using Discovery.Core.DTOs;
using Discovery.Core.Enums.Identity;
using Discovery.Core.Interfaces;
using Discovery.Core.ValueObjects;
using Discovery.Infrastructure.Services;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/reports")]
public class ReportsController(
    IMediator mediator,
    IReportService reportService,
    IReportScopeResolver scopeResolver,
    IReportExecutionQueue? executionQueue = null,
    IReportExplorerService? explorerService = null,
    IReportExplorerAiService? explorerAiService = null,
    ReportExploreConcurrencyGuard? exploreConcurrencyGuard = null) : ControllerBase
{
    /// <summary>
    /// Identidade do usuario autenticado para auditoria. Vem do token/contexto,
    /// nunca do corpo da requisicao (evita falsificacao de autoria).
    /// </summary>
    private string? CurrentUserId()
        => HttpContext.Items["UserId"] is Guid userId ? userId.ToString() : User.Identity?.Name;

    /// <summary>
    /// Resolve o escopo efetivo do usuario. Nenhum clientId vindo da requisicao e
    /// aceito fora do escopo permitido.
    /// </summary>
    private Task<ReportScopeResolution> ResolveScopeAsync(ActionType action, Guid? clientId, Guid? siteId, bool allowMultipleClients = false)
        => scopeResolver.ResolveAsync(ResourceType.Reports, action, clientId, siteId, HttpContext.RequestAborted, allowMultipleClients);

    private ObjectResult AccessDenied(string? message)
        => StatusCode(StatusCodes.Status403Forbidden, new { message = message ?? "Acesso negado." });

    /// <summary>Percent-encoding para caber em header ASCII e ser decodificado no cliente.</summary>
    private static string EncodeHeaderValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : Uri.EscapeDataString(value);

    /// <summary>Remove caracteres fora do ASCII imprimivel (headers nao aceitam).</summary>
    private static string ToAsciiHeaderValue(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : new string(value.Where(character => character >= 0x20 && character < 0x7F).ToArray());

    /// <summary>ClientId efetivo: global respeita a escolha; demais usam o escopo resolvido.</summary>
    private static Guid? EffectiveClientId(ReportScopeResolution scope, Guid? requestedClientId)
        => scope.IsGlobal ? requestedClientId : scope.ClientId;

    // --- Executions ---
    [HttpGet]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAll([FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null, allowMultipleClients: true);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var result = await mediator.Send(BuildListQuery(scope, clientId, null));
        return result.ToActionResult();
    }

    // A rota precisa ser "executions/{id}" para casar com o contrato consumido
    // pela UI (GET /api/v1/reports/executions/{id}) e com o Location devolvido
    // pelo AcceptedAtAction de RunNow.
    [HttpGet("executions/{executionId:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetById(Guid executionId, [FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var result = await mediator.Send(new GetReportExecutionQuery(executionId, EffectiveClientId(scope, clientId)));
        return result.Match<IActionResult>(success: Ok, failure: errors => errors[0].Code == "NotFound" ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) }) : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    /// <summary>
    /// Baixa o arquivo gerado por uma execucao concluida.
    /// O conteudo e servido pela API (stream), o que funciona tambem com o
    /// provedor de storage local — cuja URL pre-assinada nao e navegavel.
    /// </summary>
    [HttpGet("executions/{executionId:guid}/download")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> Download(Guid executionId, [FromQuery] Guid? clientId = null, CancellationToken cancellationToken = default)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var download = await reportService.GetDownloadAsync(executionId, EffectiveClientId(scope, clientId), cancellationToken);
        if (download is null)
            return NotFound(new { errors = new[] { new { Code = "NotFound", Message = $"No completed report file found for execution {executionId}." } } });

        return File(download.Content, download.ContentType, download.FileName, enableRangeProcessing: download.Content.CanSeek);
    }

    // --- Dataset Catalog ---
    [HttpGet("datasets")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetDatasetCatalog()
    {
        var result = await mediator.Send(new GetReportDatasetCatalogQuery());
        return result.ToActionResult();
    }


    // --- Layout schema / autocomplete / joins ---
    [HttpGet("layout-schema")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetLayoutSchema()
    {
        var result = await mediator.Send(new GetReportLayoutSchemaQuery());
        return result.ToActionResult();
    }

    [HttpGet("join-compatibility")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetJoinCompatibility()
    {
        var result = await mediator.Send(new GetReportJoinCompatibilityQuery());
        return result.ToActionResult();
    }

    [HttpGet("autocomplete")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetAutocomplete(
        [FromQuery] string? term = null,
        [FromQuery] int? datasetType = null,
        [FromQuery] string? alias = null)
    {
        var result = await mediator.Send(
            new GetReportFieldAutocompleteQuery(term, datasetType, alias));
        return result.ToActionResult();
    }

    // --- Template history / library ---
    [HttpGet("templates/{id:guid}/history")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetTemplateHistory(Guid id, [FromQuery] int limit = 50, [FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null, allowMultipleClients: true);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var effectiveClientId = EffectiveClientId(scope, clientId)
            ?? (scope.AllowedClientIds.Count == 1 ? scope.AllowedClientIds[0] : (Guid?)null);
        var forcedClientIds = !scope.IsGlobal && effectiveClientId is null && scope.AllowedClientIds.Count > 0
            ? scope.AllowedClientIds
            : null;

        var result = await mediator.Send(new GetReportTemplateHistoryQuery(id, limit, effectiveClientId, forcedClientIds));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpGet("templates/library")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListLibrary([FromQuery] int? datasetType = null)
    {
        var result = await mediator.Send(new ListReportLibraryQuery(datasetType));
        return result.ToActionResult();
    }

    [HttpPost("templates/library/{id:guid}/install")]
    [RequirePermission(ResourceType.Reports, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> InstallLibraryTemplate(Guid id, [FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.Create, clientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var result = await mediator.Send(new InstallReportLibraryTemplateCommand(
            id,
            EffectiveClientId(scope, clientId),
            CurrentUserId()));

        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetTemplateById), new { id = dto.Id }, dto),
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    // --- Templates ---
    [HttpGet("templates")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListTemplates(
        [FromQuery] Guid? clientId = null,
        [FromQuery] bool? isActive = null,
        [FromQuery] int? datasetType = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null, allowMultipleClients: true);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var effectiveClientId = EffectiveClientId(scope, clientId);
        var forcedClientIds = !scope.IsGlobal && effectiveClientId is null && scope.AllowedClientIds.Count > 0
            ? scope.AllowedClientIds
            : null;

        var result = await mediator.Send(
            new ListReportTemplatesQuery(effectiveClientId, isActive, datasetType, forcedClientIds));
        return result.ToActionResult();
    }

    [HttpGet("templates/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetTemplateById(Guid id, [FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var result = await mediator.Send(new GetReportTemplateByIdQuery(id, EffectiveClientId(scope, clientId)));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("templates")]
    [RequirePermission(ResourceType.Reports, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateTemplate([FromBody] CreateReportTemplateCommand cmd)
    {
        var scope = await ResolveScopeAsync(ActionType.Create, cmd.ClientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);
        if (!scope.IsGlobal && scope.SiteId.HasValue)
            return AccessDenied("Usuarios com acesso restrito por site nao podem criar templates de cliente inteiro.");

        var result = await mediator.Send(cmd with
        {
            ClientId = EffectiveClientId(scope, cmd.ClientId),
            CreatedBy = CurrentUserId()
        });

        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetTemplateById), new { id = dto.Id }, dto),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpPut("templates/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateTemplate(Guid id, [FromBody] UpdateReportTemplateCommand cmd)
    {
        var scope = await ResolveScopeAsync(ActionType.Edit, cmd.ClientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);
        if (!scope.IsGlobal && scope.SiteId.HasValue)
            return AccessDenied("Usuarios com acesso restrito por site nao podem editar templates de cliente inteiro.");

        var result = await mediator.Send(cmd with
        {
            Id = id,
            ClientId = EffectiveClientId(scope, cmd.ClientId),
            UpdatedBy = CurrentUserId()
        });

        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpDelete("templates/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteTemplate(Guid id, [FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.Delete, clientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);
        if (!scope.IsGlobal && scope.SiteId.HasValue)
            return AccessDenied("Usuarios com acesso restrito por site nao podem excluir templates de cliente inteiro.");

        var result = await mediator.Send(new DeleteReportTemplateCommand(id, EffectiveClientId(scope, clientId)));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    // --- Schedules ---
    [HttpGet("schedules")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListSchedules([FromQuery] Guid? clientId = null, [FromQuery] bool? isActive = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null, allowMultipleClients: true);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var effectiveClientId = EffectiveClientId(scope, clientId);
        var forcedClientIds = !scope.IsGlobal && effectiveClientId is null && scope.AllowedClientIds.Count > 0
            ? scope.AllowedClientIds
            : null;

        var result = await mediator.Send(new ListReportSchedulesQuery(effectiveClientId, isActive, forcedClientIds));
        return result.ToActionResult();
    }

    [HttpGet("schedules/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetScheduleById(Guid id, [FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var result = await mediator.Send(new GetReportScheduleQuery(id, EffectiveClientId(scope, clientId)));
        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    [HttpPost("schedules")]
    [RequirePermission(ResourceType.Reports, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateSchedule([FromBody] CreateReportScheduleCommand cmd)
    {
        var scope = await ResolveScopeAsync(ActionType.Create, cmd.ClientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);
        if (!scope.IsGlobal && scope.SiteId.HasValue)
            return AccessDenied("Usuarios com acesso restrito por site nao podem criar agendamentos de cliente inteiro.");

        var result = await mediator.Send(cmd with
        {
            ClientId = EffectiveClientId(scope, cmd.ClientId),
            CreatedBy = CurrentUserId()
        });

        return result.Match<IActionResult>(
            success: dto => CreatedAtAction(nameof(GetScheduleById), new { id = dto.Id }, dto),
            failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpPut("schedules/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateSchedule(Guid id, [FromBody] UpdateReportScheduleCommand cmd)
    {
        var scope = await ResolveScopeAsync(ActionType.Edit, cmd.ClientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);
        if (!scope.IsGlobal && scope.SiteId.HasValue)
            return AccessDenied("Usuarios com acesso restrito por site nao podem editar agendamentos de cliente inteiro.");

        var result = await mediator.Send(cmd with
        {
            Id = id,
            ClientId = EffectiveClientId(scope, cmd.ClientId),
            UpdatedBy = CurrentUserId()
        });

        return result.Match<IActionResult>(
            success: Ok,
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpDelete("schedules/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteSchedule(Guid id, [FromQuery] Guid? clientId = null)
    {
        var scope = await ResolveScopeAsync(ActionType.Delete, clientId, null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);
        if (!scope.IsGlobal && scope.SiteId.HasValue)
            return AccessDenied("Usuarios com acesso restrito por site nao podem excluir agendamentos de cliente inteiro.");

        var result = await mediator.Send(new DeleteReportScheduleCommand(id, EffectiveClientId(scope, clientId)));
        return result.Match<IActionResult>(
            success: _ => NoContent(),
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }

    // --- Run ---
    [HttpGet("executions")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListExecutions([FromQuery] Guid? clientId = null, [FromQuery] int? limit = null)
    {
        var scope = await ResolveScopeAsync(ActionType.View, clientId, null, allowMultipleClients: true);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var result = await mediator.Send(BuildListQuery(scope, clientId, limit));
        return result.ToActionResult();
    }

    private static ListReportsQuery BuildListQuery(ReportScopeResolution scope, Guid? requestedClientId, int? limit)
    {
        if (scope.IsGlobal)
            return new ListReportsQuery(requestedClientId, limit ?? 50);

        if (requestedClientId.HasValue)
            return new ListReportsQuery(requestedClientId.Value, limit ?? 50);

        return new ListReportsQuery(null, limit ?? 50, scope.AllowedClientIds);
    }

    [HttpPost("run")]
    [RequirePermission(ResourceType.Reports, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> RunNow([FromBody] RunReportNowCommand cmd)
    {
        var scope = await ResolveScopeAsync(ActionType.Execute, cmd.ClientId, cmd.SiteId);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var effectiveClientId = EffectiveClientId(scope, cmd.ClientId);
        var result = await mediator.Send(cmd with
        {
            ClientId = effectiveClientId,
            SiteId = scope.IsGlobal ? cmd.SiteId : scope.SiteId,
            CreatedBy = CurrentUserId()
        });

        return result.Match<IActionResult>(
            success: dto =>
            {
                executionQueue?.TryEnqueue(dto.ExecutionId, effectiveClientId);
                return AcceptedAtAction(nameof(GetById), new { executionId = dto.ExecutionId }, dto);
            },
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    private Guid? CurrentUserGuid()
        => HttpContext.Items["UserId"] is Guid userId ? userId : (Guid.TryParse(User.Identity?.Name, out var parsed) ? parsed : null);

    // --- Explorer (Consulta Interativa / BI) ---

    [HttpPost("explore")]
    [EnableRateLimiting("ReportsExplore")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> Explore([FromBody] ReportExploreRequest request, CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de Consulta Interativa indisponível." });

        var scope = await ResolveScopeAsync(ActionType.View, request.ClientId, request.SiteId, allowMultipleClients: false);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var userId = CurrentUserGuid();
        IDisposable? lease = null;
        if (exploreConcurrencyGuard is not null)
        {
            var acquired = await exploreConcurrencyGuard.TryAcquireAsync(userId ?? Guid.Empty, TimeSpan.FromMilliseconds(200), cancellationToken);
            if (!acquired.Acquired)
                return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Limite de consultas interativas simultâneas atingido. Tente novamente em instantes." });
            lease = acquired.Lease;
        }

        using (lease)
        {
            try
            {
                var response = await explorerService.ExploreAsync(request, scope, userId, cancellationToken);
                return Ok(response);
            }
            catch (UnauthorizedAccessException ex)
            {
                return AccessDenied(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (TimeoutException ex)
            {
                return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = ex.Message });
            }
        }
    }

    [HttpPost("explore/export")]
    [EnableRateLimiting("ReportsExplore")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ExportExplore([FromBody] ReportExploreExportRequest request, CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de exportação indisponível." });

        var query = request.Query ?? new ReportExploreRequest();
        var scope = await ResolveScopeAsync(ActionType.View, query.ClientId, query.SiteId, allowMultipleClients: false);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var userId = CurrentUserGuid();
        IDisposable? lease = null;
        if (exploreConcurrencyGuard is not null)
        {
            var acquired = await exploreConcurrencyGuard.TryAcquireAsync(userId ?? Guid.Empty, TimeSpan.FromMilliseconds(200), cancellationToken);
            if (!acquired.Acquired)
                return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Limite de consultas interativas simultâneas atingido. Tente novamente em instantes." });
            lease = acquired.Lease;
        }

        using (lease)
        {
            try
            {
                var exported = await explorerService.ExportAsync(request, scope, userId, cancellationToken);
                return File(exported.Content, exported.ContentType, exported.FileName);
            }
            catch (UnauthorizedAccessException ex)
            {
                return AccessDenied(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (TimeoutException ex)
            {
                return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = ex.Message });
            }
        }
    }

    [HttpGet("explorers")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ListExplorers(
        [FromQuery] string? visibility = null,
        [FromQuery] bool includeArchived = false,
        [FromQuery] string? kind = null,
        CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de Consulta Interativa indisponível." });

        var userId = CurrentUserGuid();
        if (!userId.HasValue)
            return Unauthorized();

        var items = await explorerService.ListAsync(userId.Value, visibility, includeArchived, kind, cancellationToken);
        return Ok(items);
    }

    [HttpGet("explorers/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetExplorerById(Guid id, CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de Consulta Interativa indisponível." });

        var userId = CurrentUserGuid();
        if (!userId.HasValue)
            return Unauthorized();

        var item = await explorerService.GetByIdAsync(id, userId.Value, cancellationToken);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("explorers")]
    [RequirePermission(ResourceType.Reports, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> CreateExplorer([FromBody] CreateReportExplorerRequest request, CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de Consulta Interativa indisponível." });

        var userId = CurrentUserGuid();
        if (!userId.HasValue)
            return Unauthorized();

        try
        {
            var created = await explorerService.CreateAsync(request, userId.Value, cancellationToken);
            return CreatedAtAction(nameof(GetExplorerById), new { id = created.Id }, created);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPut("explorers/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.Edit, ScopeSource.AccessList)]
    public async Task<IActionResult> UpdateExplorer(Guid id, [FromBody] UpdateReportExplorerRequest request, CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de Consulta Interativa indisponível." });

        var userId = CurrentUserGuid();
        if (!userId.HasValue)
            return Unauthorized();

        try
        {
            var updated = await explorerService.UpdateAsync(id, request, userId.Value, cancellationToken);
            return updated is null ? NotFound() : Ok(updated);
        }
        catch (UnauthorizedAccessException ex)
        {
            return AccessDenied(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpDelete("explorers/{id:guid}")]
    [RequirePermission(ResourceType.Reports, ActionType.Delete, ScopeSource.AccessList)]
    public async Task<IActionResult> DeleteExplorer(Guid id, CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de Consulta Interativa indisponível." });

        var userId = CurrentUserGuid();
        if (!userId.HasValue)
            return Unauthorized();

        try
        {
            var deleted = await explorerService.DeleteAsync(id, userId.Value, cancellationToken);
            return deleted ? NoContent() : NotFound();
        }
        catch (UnauthorizedAccessException ex)
        {
            return AccessDenied(ex.Message);
        }
    }

    [HttpPost("explorers/{id:guid}/save-as-template")]
    [RequirePermission(ResourceType.Reports, ActionType.Create, ScopeSource.AccessList)]
    public async Task<IActionResult> SaveExplorerAsTemplate(Guid id, [FromBody] SaveExplorerAsTemplateRequest request, CancellationToken cancellationToken = default)
    {
        if (explorerService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de Consulta Interativa indisponível." });

        var userId = CurrentUserGuid();
        if (!userId.HasValue)
            return Unauthorized();

        var scope = await ResolveScopeAsync(ActionType.Create, request.ClientId, null, allowMultipleClients: request.ClientId is null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        try
        {
            var result = await explorerService.SaveAsTemplateAsync(id, request, scope, userId.Value, CurrentUserId(), cancellationToken);
            return result is null ? NotFound() : Ok(result);
        }
        catch (UnauthorizedAccessException ex)
        {
            return AccessDenied(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("explorer/ai-status")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> GetExplorerAiStatus([FromQuery] Guid? clientId = null, [FromQuery] Guid? siteId = null, CancellationToken cancellationToken = default)
    {
        if (explorerAiService is null)
            return Ok(new ReportExplorerAiStatusResponse { Enabled = false, Reason = "Assistente de IA não registrado." });

        var scope = await ResolveScopeAsync(ActionType.View, clientId, siteId, allowMultipleClients: clientId is null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var status = await explorerAiService.GetStatusAsync(scope, cancellationToken);
        return Ok(status);
    }

    [HttpPost("explorer/ai-assist")]
    [EnableRateLimiting("ReportsExplore")]
    [RequirePermission(ResourceType.Reports, ActionType.View, ScopeSource.AccessList)]
    public async Task<IActionResult> ExplorerAiAssist([FromBody] ReportExplorerAiAssistRequest request, CancellationToken cancellationToken = default)
    {
        if (explorerAiService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Assistente de IA não disponível." });

        var userId = CurrentUserGuid();
        if (!userId.HasValue)
            return Unauthorized();

        var scope = await ResolveScopeAsync(ActionType.View, request.ClientId, request.SiteId, allowMultipleClients: request.ClientId is null);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var response = await explorerAiService.AssistAsync(request, scope, userId.Value, cancellationToken);
        return Ok(response);
    }

    // --- Preview ---
    [HttpPost("preview")]
    [RequirePermission(ResourceType.Reports, ActionType.Execute, ScopeSource.AccessList)]
    public async Task<IActionResult> Preview([FromBody] PreviewReportCommand cmd)
    {
        var scope = await ResolveScopeAsync(ActionType.Execute, cmd.ClientId, cmd.SiteId);
        if (!scope.Allowed)
            return AccessDenied(scope.Error);

        var result = await mediator.Send(cmd with
        {
            ClientId = EffectiveClientId(scope, cmd.ClientId),
            SiteId = scope.IsGlobal ? cmd.SiteId : scope.SiteId
        });

        return result.Match<IActionResult>(
            success: dto =>
            {
                // Headers HTTP sao ASCII/ISO-8859-1. Titulos de relatorio tem
                // acentos ("Novo Relatorio" com o-acento) e o Kestrel derruba a
                // resposta com "Invalid non-ASCII or control character in header"
                // — que o middleware converte em 400. Percent-encoding mantem o
                // valor recuperavel pelo cliente em um canal ASCII.
                Response.Headers["X-Report-RowCount"] = dto.RowCount?.ToString() ?? string.Empty;
                Response.Headers["X-Report-Title"] = EncodeHeaderValue(dto.Title);
                Response.Headers["X-Report-Format"] = ToAsciiHeaderValue(dto.Format);
                Response.Headers["X-Report-Preview"] = "true";
                if (!string.IsNullOrWhiteSpace(dto.Disposition))
                    Response.Headers["Content-Disposition"] = ToAsciiHeaderValue(dto.Disposition);

                if (!string.IsNullOrWhiteSpace(dto.Html))
                    return Content(dto.Html, dto.ContentType);

                if (dto.Content is not null)
                    return File(dto.Content, dto.ContentType);

                return NoContent();
            },
            failure: errors => errors[0].Code == "NotFound"
                ? NotFound(new { errors = errors.Select(e => new { e.Code, e.Message }) })
                : BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }
}
