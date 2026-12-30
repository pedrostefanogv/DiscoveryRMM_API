using Discovery.Core.Cqrs.Reports.Queries;
using Discovery.Core.Entities;
using Discovery.Core.Enums;
using Discovery.Core.Interfaces;
using Discovery.Infrastructure.Cqrs.Reports;
using Discovery.Infrastructure.Services;

namespace Discovery.Tests;

/// <summary>
/// Testa a criação de templates de relatório via CreateReportTemplateCommandHandler
/// (substitui os antigos testes de validators FluentValidation, removidos junto com
/// os tipos CreateReportTemplateRequestValidator/CreateReportTemplateRequest).
/// </summary>
public class ReportValidatorsTests
{
    [Test]
    public void CreateTemplate_WhenDefaultFormatIsMarkdown_AcceptsRequest()
    {
        var repo = new FakeReportTemplateRepository();
        var handler = new CreateReportTemplateCommandHandler(repo, new ReportDatasetCatalogProvider());

        var result = handler.Handle(new CreateReportTemplateCommand(
            ClientId: null,
            Name: "Template markdown",
            Description: null,
            Instructions: null,
            ExecutionSchemaJson: null,
            DatasetType: (int)ReportDatasetType.AgentHardware,
            DefaultFormat: (int)ReportFormat.Markdown,
            LayoutJson: "{}",
            FiltersJson: null), CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.DefaultFormat, Is.EqualTo((int)ReportFormat.Markdown));
        Assert.That(result.Value.DatasetType, Is.EqualTo((int)ReportDatasetType.AgentHardware));
    }

    [Test]
    public void CreateTemplate_WhenCsvIsDefaultFormat_MapsCsv()
    {
        var repo = new FakeReportTemplateRepository();
        var handler = new CreateReportTemplateCommandHandler(repo, new ReportDatasetCatalogProvider());

        var result = handler.Handle(new CreateReportTemplateCommand(
            ClientId: null,
            Name: "Template csv",
            Description: null,
            Instructions: null,
            ExecutionSchemaJson: null,
            DatasetType: (int)ReportDatasetType.AgentHardware,
            DefaultFormat: (int)ReportFormat.Csv,
            LayoutJson: "{}",
            FiltersJson: null), CancellationToken.None).GetAwaiter().GetResult();

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.DefaultFormat, Is.EqualTo((int)ReportFormat.Csv));
    }

    private sealed class FakeReportTemplateRepository : IReportTemplateRepository
    {
        public Task<ReportTemplate> CreateAsync(ReportTemplate template)
            => Task.FromResult(template);

        public Task<ReportTemplate?> GetByIdAsync(Guid id, Guid? clientId = null)
            => Task.FromResult<ReportTemplate?>(null);

        public Task<IReadOnlyList<ReportTemplate>> GetAllAsync(Guid? clientId = null, ReportDatasetType? datasetType = null, bool? isActive = true, IReadOnlyCollection<Guid>? forcedClientIds = null)
            => Task.FromResult<IReadOnlyList<ReportTemplate>>(Array.Empty<ReportTemplate>());

        public Task<IReadOnlyList<ReportTemplateHistory>> GetHistoryAsync(Guid templateId, int limit = 50)
            => Task.FromResult<IReadOnlyList<ReportTemplateHistory>>(Array.Empty<ReportTemplateHistory>());

        public Task UpdateAsync(ReportTemplate template) => Task.CompletedTask;

        public Task<bool> DeleteAsync(Guid id, Guid? clientId = null)
            => Task.FromResult(true);

        public Task<int> DeleteHistoryOlderThanAsync(DateTime cutoff)
            => Task.FromResult(0);

        public Task<IReadOnlyList<ReportTemplate>> GetBuiltInAsync(ReportDatasetType? datasetType = null)
            => Task.FromResult<IReadOnlyList<ReportTemplate>>(Array.Empty<ReportTemplate>());
    }
}

