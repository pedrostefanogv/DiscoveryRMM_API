namespace Discovery.Core.Entities;

/// <summary>
/// Modelo salvo de Consulta Interativa / BI (Discovery Reports Explorer).
/// Exclusivo para operadores internos (fora do Portal do Cliente).
/// </summary>
public class ReportExplorer
{
    public const string VisibilityPrivate = "private";
    public const string VisibilityTeam = "team";

    public const string KindReport = "report";
    public const string KindDashboard = "dashboard";

    public Guid Id { get; set; }

    /// <summary>Usuário proprietário do modelo salvo.</summary>
    public Guid OwnerUserId { get; set; }

    /// <summary>Visibilidade do modelo: "private" (pessoal) ou "team" (equipe interna).</summary>
    public string Visibility { get; set; } = VisibilityPrivate;

    /// <summary>Tipo do item salvo: "report" (relatório/consulta exportável) ou "dashboard" (painel para TV/Wallboard).</summary>
    public string Kind { get; set; } = KindReport;

    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>Definição JSON da consulta (fontes, joins, filtros, ordenação, janela de datas).</summary>
    public string QueryDefinitionJson { get; set; } = "{}";

    /// <summary>Definição JSON dos widgets do canvas BI (KPIs, gráficos, tabelas).</summary>
    public string WidgetsJson { get; set; } = "[]";

    /// <summary>Template de relatório vinculado quando convertido via save-as-template.</summary>
    public Guid? LinkedTemplateId { get; set; }

    public bool IsArchived { get; set; } = false;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid? UpdatedByUserId { get; set; }
}
