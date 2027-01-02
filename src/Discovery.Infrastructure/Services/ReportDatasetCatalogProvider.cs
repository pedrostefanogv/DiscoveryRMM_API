using Discovery.Core.Cqrs.Reports.Queries;

namespace Discovery.Infrastructure.Services;

/// <summary>
/// Fornece o catálogo estático de datasets disponíveis para relatórios.
/// Os metadados (campos, filtros, capacidades de join) espelham as consultas
/// implementadas em <see cref="ReportDatasetQueryService"/>.
/// </summary>
public interface IReportDatasetCatalogProvider
{
    IReadOnlyList<ReportDatasetCatalogItemDto> GetAll();
}

public sealed class ReportDatasetCatalogProvider : IReportDatasetCatalogProvider
{
    private static readonly string[] AllFormats = ["xlsx", "csv", "markdown"];

    private static readonly HashSet<string> GlobalOnlyDatasetKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "technicianMetrics",
        "aiCostUsage",
        "configurationAudit",
        "logs",
        "p2pTelemetry",
        "automaticLabelRules",
        "automationScripts",
        "softwareCatalog",
        "appPackages",
        "autoTicketExecutions",
        "knowledgeBase",
    };

    private static readonly string[] JoinAgent = ["agentId"];
    private static readonly string[] JoinAgentClientSite = ["agentId", "clientId", "siteId"];
    private static readonly string[] JoinClientSite = ["clientId", "siteId"];
    private static readonly string[] JoinClient = ["clientId"];

    private readonly IReadOnlyList<ReportDatasetCatalogItemDto> _catalog;

    public ReportDatasetCatalogProvider()
    {
        _catalog = BuildCatalog();
    }

    public IReadOnlyList<ReportDatasetCatalogItemDto> GetAll() => _catalog;

    private static IReadOnlyList<ReportDatasetCatalogItemDto> BuildCatalog()
    {
        var items = new List<ReportDatasetCatalogItemDto>();

        void Add(
            string key,
            int datasetType,
            string name,
            string description,
            string[] fields,
            string[] joinKeys,
            string[] filters,
            params (string Field, string Label, string DataType, bool IsJoinKey)[] metadata)
        {
            var fieldMetadata = fields
                .Select(field =>
                {
                    var meta = metadata.FirstOrDefault(m => m.Field == field);
                    return new ReportDatasetFieldMetadataDto(
                        Field: field,
                        Label: meta.Label ?? FormatLabel(field),
                        DataType: meta.DataType ?? InferDataType(field),
                        IsJoinKey: joinKeys.Contains(field) || meta.IsJoinKey,
                        // Alias único por campo: {prefixo do dataset}.{campo}
                        // (ex: "sw.softwareName"). Garante unicidade global, já que
                        // o prefixo sozinho se repetiria para todos os campos.
                        DefaultAlias: $"{GetDefaultAlias(key)}.{field}",
                        DatasetName: name);
                })
                .ToList();

            var filterDefs = filters
                .Select(f => new ReportDatasetFilterDto(f, InferFilterType(f), Required: false, Label: FormatLabel(f)))
                .ToList();

            var isGlobalOnly = GlobalOnlyDatasetKeys.Contains(key);
            items.Add(new ReportDatasetCatalogItemDto(
                Key: key,
                Type: key,
                DatasetType: datasetType,
                Name: name,
                Description: description,
                Fields: fields,
                FieldMetadata: fieldMetadata,
                Filters: filterDefs,
                // Preenchido depois, em BuildJoinCapabilities: as capacidades
                // dependem de TODOS os datasets já estarem no catálogo.
                JoinCapabilities: [],
                DefaultFormat: "xlsx",
                SupportedFormats: AllFormats,
                IsGlobalOnly: isGlobalOnly,
                ScopeTier: isGlobalOnly ? "GlobalOnly" : "TenantScoped"));
        }

        Add("softwareInventory", 0, "Inventário de Software",
            "Aplicativos instalados nos agentes, com versão, fabricante e último visto.",
            ["clientName", "siteName", "agentId", "agentHostname", "automaticLabels", "softwareName", "publisher", "version", "lastSeenAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "softwareName"],
            ("agentId", "Agente", "guid", true),
            ("softwareName", "Software", "string", false),
            ("publisher", "Fabricante", "string", false),
            ("version", "Versão", "string", false),
            ("lastSeenAt", "Última vez visto", "datetime", false));

        Add("logs", 1, "Logs",
            "Registros de log do sistema e dos agentes, com nível, origem e mensagem.",
            ["id", "siteId", "siteName", "agentId", "agentHostname", "type", "level", "source", "message", "createdAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "from", "to"],
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("level", "Nível", "string", false),
            ("source", "Origem", "string", false),
            ("message", "Mensagem", "string", false),
            ("createdAt", "Data", "datetime", false));

        Add("configurationAudit", 2, "Auditoria de Configuração",
            "Histórico de alterações de configuração, com entidade, campo e responsável.",
            ["entityType", "entityId", "fieldName", "oldValue", "newValue", "reason", "changedBy", "changedAt"],
            JoinAgentClientSite,
            ["from", "to", "changedBy"],
            ("entityType", "Entidade", "string", false),
            ("fieldName", "Campo", "string", false),
            ("changedBy", "Alterado por", "string", false),
            ("changedAt", "Alterado em", "datetime", false));

        Add("tickets", 3, "Chamados (Tickets)",
            "Tickets abertos, prioridade, SLA, primeira resposta, avaliação e faixa de aging.",
            ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "departmentId", "departmentName", "category", "assignedToUserId", "assignedToUserName", "title", "priority", "workflowStateId", "workflowStateName", "slaExpiresAt", "slaFirstResponseExpiresAt", "firstRespondedAt", "slaPausedSeconds", "slaBreached", "rating", "ratedAt", "agingBucket", "createdAt", "closedAt", "templateId", "templateName"],
            JoinAgentClientSite,
            ["siteId", "workflowStateId", "templateId", "from", "to"],
            ("clientId", "Cliente (ID)", "guid", true),
            ("clientName", "Cliente", "string", false),
            ("siteId", "Site (ID)", "guid", true),
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("departmentId", "Departamento (ID)", "guid", false),
            ("departmentName", "Departamento", "string", false),
            ("category", "Categoria", "string", false),
            ("assignedToUserId", "Responsável (ID)", "guid", false),
            ("assignedToUserName", "Responsável", "string", false),
            ("title", "Título", "string", false),
            ("priority", "Prioridade", "string", false),
            ("workflowStateId", "Status (ID)", "guid", false),
            ("workflowStateName", "Status", "string", false),
            ("slaFirstResponseExpiresAt", "Prazo FRT", "datetime", false),
            ("firstRespondedAt", "Primeira resposta em", "datetime", false),
            ("slaPausedSeconds", "Segundos em pausa", "number", false),
            ("rating", "Avaliação (CSAT)", "number", false),
            ("ratedAt", "Avaliado em", "datetime", false),
            ("agingBucket", "Faixa de aging", "string", false),
            ("createdAt", "Aberto em", "datetime", false),
            ("closedAt", "Fechado em", "datetime", false),
            ("templateName", "Template de abertura", "string", false));

        Add("ticketAnswers", 23, "Respostas do Questionário",
            "Respostas do mini questionário dos templates de chamado (uma linha por resposta).",
            ["ticketId", "ticketTitle", "clientId", "siteId", "agentId", "templateId", "templateName", "questionKey", "questionLabel", "valueText", "createdAt"],
            ["clientId", "siteId", "agentId"],
            ["siteId", "templateId", "questionKey", "valueText", "from", "to"],
            ("ticketId", "Chamado", "guid", true),
            ("ticketTitle", "Título do chamado", "string", false),
            ("templateId", "Template", "guid", false),
            ("templateName", "Template de abertura", "string", false),
            ("questionKey", "Chave da pergunta", "string", false),
            ("questionLabel", "Pergunta", "string", false),
            ("valueText", "Resposta", "string", false),
            ("createdAt", "Respondido em", "datetime", false));

        Add("agentHardware", 4, "Hardware dos Agentes",
            "Inventário de hardware: SO, processador, formato/domínio, memória, GPU, discos, placa-mãe e BIOS.",
            ["clientName", "siteName", "agentId", "agentHostname", "automaticLabels", "manufacturer", "model", "serialNumber", "osName", "osVersion", "osBuild", "osArchitecture", "processor", "processorCores", "processorThreads", "processorArchitecture", "processorFrequencyGhz", "processorSocket", "processorTdpWatts", "processorReleaseDate", "isServer", "machineType", "isLaptop", "domain", "partOfDomain", "machineScore", "totalMemoryGB", "totalMemoryBytes", "gpuModel", "gpuMemoryGB", "gpuDriverVersion", "totalDisksCount", "motherboardManufacturer", "motherboardModel", "motherboardSerialNumber", "biosVersion", "biosManufacturer", "biosDate", "biosSerialNumber", "inventorySchemaVersion", "inventoryCollectedAt", "collectedAt"],
            JoinAgentClientSite,
            ["siteId", "agentId"],
            ("agentId", "Agente", "guid", true),
            ("agentHostname", "Hostname", "string", false),
            ("osName", "SO", "string", false),
            ("processor", "Processador", "string", false),
            ("processorReleaseDate", "Lançamento da CPU", "string", false),
            ("isServer", "Servidor", "boolean", false),
            ("machineType", "Tipo de máquina", "string", false),
            ("isLaptop", "Notebook", "boolean", false),
            ("domain", "Domínio", "string", false),
            ("partOfDomain", "Em domínio", "boolean", false),
            ("machineScore", "Score da máquina", "number", false),
            ("totalMemoryGB", "RAM (GB)", "number", false),
            ("totalDisksCount", "Discos", "number", false),
            ("collectedAt", "Coletado em", "datetime", false));

        Add("agentInventoryComposite", 5, "Inventário Composto",
            "Software + hardware por agente em uma única fonte.",
            ["clientName", "siteName", "agentId", "agentHostname", "automaticLabels", "osName", "osVersion", "processor", "totalMemoryGB", "totalDisksCount", "softwareName", "publisher", "softwareVersion", "softwareLastSeenAt", "hardwareCollectedAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "softwareName"],
            ("agentId", "Agente", "guid", true),
            ("agentHostname", "Hostname", "string", false),
            ("softwareName", "Software", "string", false),
            ("osName", "SO", "string", false),
            ("totalMemoryGB", "RAM (GB)", "number", false));

        Add("agentLabels", 6, "Labels dos Agentes",
            "Labels aplicados aos agentes, com origem e data de aplicação.",
            ["agentId", "agentHostname", "agentName", "clientId", "clientName", "siteId", "siteName", "labelName", "labelSource", "labelAppliedAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "labelName"],
            ("agentId", "Agente", "guid", true),
            ("labelName", "Label", "string", false),
            ("labelSource", "Origem", "string", false),
            ("labelAppliedAt", "Aplicado em", "datetime", false));

        Add("automaticLabelRules", 7, "Regras de Labels Automáticas",
            "Regras de rotulagem automática e seus impactos.",
            ["ruleId", "ruleName", "labelName", "ruleDescription", "isActive", "conditionExpression", "matchCount", "affectedAgentHostnames", "createdAt"],
            ["labelName", "ruleId"],
            ["labelName"],
            ("ruleId", "Regra", "guid", true),
            ("ruleName", "Nome da regra", "string", false),
            ("labelName", "Label", "string", true),
            ("matchCount", "Agentes afetados", "number", false));

        Add("automationExecutions", 8, "Execuções de Automação",
            "Histórico de execuções de tarefas e scripts de automação.",
            ["executionId", "commandId", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "taskId", "scriptId", "sourceType", "status", "exitCode", "errorMessage", "createdAt", "completedAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "taskId", "scriptId"],
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("status", "Status", "string", false),
            ("exitCode", "Exit Code", "number", false),
            ("createdAt", "Criado em", "datetime", false));

        Add("agentMonitoringEvents", 9, "Eventos de Monitoramento",
            "Eventos de monitoramento de agentes com alertas e métricas.",
            ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "alertCode", "severity", "title", "message", "metricKey", "metricValue", "source", "correlationId", "occurredAt", "createdAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "severity", "from", "to"],
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("severity", "Severidade", "string", false),
            ("title", "Título", "string", false),
            ("occurredAt", "Ocorrido em", "datetime", false));

        Add("agentAlerts", 10, "Alertas Nativos ao Usuário",
            "Definições de alertas nativos do agente (Toast/Modal) exibidos ao usuário final no endpoint.",
            ["id", "clientId", "name", "severity", "enabled", "metricKey", "threshold", "scopeType", "createdAt", "updatedAt"],
            JoinClient,
            ["severity"],
            ("name", "Título", "string", false),
            ("severity", "Severidade (ícone)", "string", false),
            ("threshold", "Limiar", "number", false));

        Add("p2pTelemetry", 11, "Telemetria P2P",
            "Métricas de replicação e desempenho dos peers P2P. Bytes e replicações são INCREMENTOS do período (contadores cumulativos normalizados, reset-aware); o valor absoluto desde o início do processo do agent fica nas colunas *Cumulative.",
            ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "collectedAt", "receivedAt", "publishedArtifacts", "replicationsStarted", "replicationsSucceeded", "replicationsFailed", "bytesServed", "bytesDownloaded", "replicationsStartedCumulative", "replicationsSucceededCumulative", "replicationsFailedCumulative", "bytesServedCumulative", "bytesDownloadedCumulative", "activeReplications", "hostCpuPercent", "hostMemoryPercent", "hostDiskBusyPercent", "hostCpuCores", "hostRamGB", "knownPeers", "connectedPeers", "planTotalAgents", "planSelectedSeeds"],
            JoinAgentClientSite,
            ["siteId", "agentId", "from", "to"],
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("bytesServed", "Bytes servidos", "number", false),
            ("bytesDownloaded", "Bytes baixados", "number", false),
            ("knownPeers", "Peers conhecidos", "number", false),
            ("connectedPeers", "Peers conectados", "number", false));

        Add("agentDisks", 12, "Discos dos Agentes",
            "Informações de discos: tamanho, uso, sistema de arquivos e saúde.",
            ["agentId", "agentHostname", "siteName", "clientName", "diskName", "sizeBytes", "freeBytes", "fileSystem", "interface", "type", "serialNumber", "healthStatus", "collectedAt"],
            JoinAgentClientSite,
            ["siteId", "agentId"],
            ("agentId", "Agente", "guid", true),
            ("diskName", "Disco", "string", false),
            ("sizeBytes", "Tamanho (bytes)", "number", false),
            ("freeBytes", "Livre (bytes)", "number", false),
            ("healthStatus", "Saúde", "string", false));

        Add("networkAdapters", 13, "Adaptadores de Rede",
            "Adaptadores de rede dos agentes com endereços e velocidade.",
            ["agentId", "agentHostname", "siteName", "clientName", "adapterName", "macAddress", "ipAddresses", "speedMbps", "isDefault", "collectedAt"],
            JoinAgentClientSite,
            ["agentId"],
            ("agentId", "Agente", "guid", true),
            ("adapterName", "Adaptador", "string", false),
            ("macAddress", "MAC", "string", false),
            ("ipAddresses", "IPs", "string", false),
            ("speedMbps", "Velocidade (Mbps)", "number", false));

        Add("listeningPorts", 14, "Portas em Escuta",
            "Portas TCP/UDP em escuta nos agentes.",
            ["agentId", "agentHostname", "siteName", "clientName", "port", "protocol", "processName", "state", "collectedAt"],
            JoinAgentClientSite,
            ["agentId", "port", "processName", "state"],
            ("agentId", "Agente", "guid", true),
            ("port", "Porta", "number", false),
            ("protocol", "Protocolo", "string", false),
            ("processName", "Processo", "string", false));

        Add("printers", 15, "Impressoras",
            "Impressoras instaladas nos agentes.",
            ["agentId", "agentHostname", "siteName", "clientName", "printerName", "driverName", "portName", "isDefault", "isShared", "collectedAt"],
            JoinAgentClientSite,
            ["agentId"],
            ("agentId", "Agente", "guid", true),
            ("printerName", "Impressora", "string", false),
            ("driverName", "Driver", "string", false),
            ("isDefault", "Padrão", "boolean", false));

        Add("softwareCatalog", 16, "Catálogo de Software (Global)",
            "Catálogo global central de softwares conhecidos (compartilhado entre clientes).",
            ["id", "name", "publisher", "updatedAt"],
            [],
            ["publisher"],
            ("name", "Nome", "string", false),
            ("publisher", "Fabricante", "string", false));

        Add("automationScripts", 17, "Scripts de Automação",
            "Scripts de automação disponíveis.",
            ["id", "clientId", "name", "language", "isActive", "createdAt", "updatedAt"],
            JoinClient,
            ["language"],
            ("name", "Nome", "string", false),
            ("language", "Linguagem", "string", false),
            ("isActive", "Ativo", "boolean", false));

        Add("appPackages", 18, "Pacotes de Aplicativos (Global)",
            "Pacotes globais de aplicativos gerenciados no sistema (compartilhado entre clientes).",
            ["id", "name", "publisher", "version", "source", "category", "isActive", "description", "updatedAt"],
            [],
            ["source", "category"],
            ("name", "Nome", "string", false),
            ("publisher", "Fabricante", "string", false),
            ("version", "Versão", "string", false),
            ("category", "Categoria", "string", false));

        Add("ticketActivity", 19, "Atividade de Chamados",
            "Log de ações em tickets.",
            ["id", "ticketId", "clientId", "action", "changedBy", "oldValue", "newValue", "createdAt"],
            JoinClient,
            ["ticketId", "action", "from", "to"],
            ("ticketId", "Ticket", "guid", true),
            ("action", "Ação", "string", false),
            ("changedBy", "Alterado por", "string", false),
            ("createdAt", "Data", "datetime", false));

        Add("ticketEscalations", 20, "Regras de Escalonamento",
            "Regras de escalonamento de tickets.",
            ["id", "clientId", "name", "escalationLevel", "isActive", "createdAt", "updatedAt"],
            JoinClient,
            ["escalationLevel"],
            ("name", "Nome", "string", false),
            ("escalationLevel", "Nível", "number", false),
            ("isActive", "Ativo", "boolean", false));

        Add("customFields", 21, "Campos Personalizados",
            "Definições de campos personalizados por entidade.",
            ["id", "clientId", "entityName", "fieldName", "valueType", "isRequired", "isActive", "createdAt", "updatedAt"],
            JoinClient,
            ["entityName"],
            ("entityName", "Entidade", "string", false),
            ("fieldName", "Campo", "string", false),
            ("valueType", "Tipo", "string", false),
            ("isRequired", "Obrigatório", "boolean", false));

        Add("knowledgeBase", 22, "Base de Conhecimento",
            "Artigos da base de conhecimento.",
            ["id", "clientId", "title", "category", "status", "author", "updatedAt", "createdAt"],
            JoinClient,
            ["status", "category"],
            ("title", "Título", "string", false),
            ("category", "Categoria", "string", false),
            ("status", "Status", "string", false),
            ("author", "Autor", "string", false),
            ("updatedAt", "Atualizado em", "datetime", false));


        Add("windowsUpdates", 24, "Atualizações do Windows",
            "Inventário de patches (KB) por agente: pendentes, instaladas, recusadas, severidade, classificação e reinício. Use o filtro onlyPending=true para a lista de pendências.",
            ["clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "automaticLabels",
             "updateKey", "kbIds", "kbId", "title", "classification", "severity",
             "isPending", "isInstalled", "isHidden", "requiresReboot",
             "approvalState", "approvalSource", "status",
             "publishedAt", "reportedAt", "installedAt", "installResultCode", "installError", "supportUrl"],
            JoinAgentClientSite,
            ["siteId", "agentId", "updateKey", "kb", "severity", "status", "approvalState", "onlyPending", "from", "to"],
            ("agentId", "Agente", "guid", true),
            ("agentHostname", "Hostname", "string", false),
            ("updateKey", "Chave da atualização", "string", false),
            ("kbIds", "KBs", "string", false),
            ("title", "Título", "string", false),
            ("classification", "Classificação", "string", false),
            ("severity", "Severidade", "string", false),
            ("isPending", "Pendente", "boolean", false),
            ("isInstalled", "Instalada", "boolean", false),
            ("requiresReboot", "Requer reinício", "boolean", false),
            ("approvalState", "Aprovação", "string", false),
            ("status", "Status", "string", false),
            ("reportedAt", "Reportada em", "datetime", false),
            ("publishedAt", "Publicada em", "datetime", false),
            ("installedAt", "Instalada em", "datetime", false));

        Add("patchCompliance", 25, "Conformidade de Patches (por agente)",
            "Uma linha por agente: pendências acionáveis, críticas, recusadas, aprovadas, instaladas, status do scan e reinício pendente.",
            ["clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "agentDisplayName",
             "automaticLabels", "status", "osName", "osVersion", "agentVersion",
             "pendingCount", "criticalCount", "deniedCount", "approvedCount", "installedCount",
             "pendingReboot", "pendingRebootReasons", "scanStatus", "lastScanAt", "lastSeenAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "pendingReboot", "scanStatus", "onlyWithPending", "from", "to", "orderBy"],
            ("agentId", "Agente", "guid", true),
            ("agentHostname", "Hostname", "string", false),
            ("pendingCount", "Pendentes", "number", false),
            ("criticalCount", "Críticas", "number", false),
            ("deniedCount", "Recusadas", "number", false),
            ("approvedCount", "Aprovadas", "number", false),
            ("installedCount", "Instaladas", "number", false),
            ("pendingReboot", "Reinício pendente", "boolean", false),
            ("scanStatus", "Status do scan", "string", false),
            ("lastScanAt", "Último scan", "datetime", false));

        Add("patchApprovals", 26, "Aprovações de Patches",
            "Regras de aprovação/recusa de atualizações por escopo (Global, Cliente, Site, Agente).",
            ["scopeType", "scopeId", "clientId", "siteId", "agentId", "updateKey", "kbId",
             "action", "reason", "createdBy", "updatedBy", "createdAt", "updatedAt"],
            ["clientId", "siteId", "agentId"],
            ["scopeType", "action", "updateKey", "kb", "changedBy", "from", "to"],
            ("scopeType", "Escopo", "string", false),
            ("updateKey", "Atualização", "string", false),
            ("kbId", "KB", "string", false),
            ("action", "Ação", "string", false),
            ("reason", "Motivo", "string", false),
            ("updatedBy", "Alterado por", "string", false),
            ("updatedAt", "Atualizada em", "datetime", false));

        Add("patchApprovalAudit", 27, "Auditoria de Aprovações de Patches",
            "Histórico de criação/alteração/remoção de aprovações, com usuário, IP e motivo.",
            ["changeType", "scopeType", "scopeId", "clientId", "siteId", "agentId",
             "updateKey", "kbId", "oldAction", "newAction", "reason",
             "changedBy", "ipAddress", "changedAt"],
            ["clientId", "siteId", "agentId"],
            ["changeType", "scopeType", "action", "updateKey", "kb", "changedBy", "from", "to"],
            ("changeType", "Tipo de mudança", "string", false),
            ("scopeType", "Escopo", "string", false),
            ("updateKey", "Atualização", "string", false),
            ("newAction", "Nova ação", "string", false),
            ("changedBy", "Alterado por", "string", false),
            ("changedAt", "Alterado em", "datetime", false));

        Add("agents", 28, "Agentes (inventário e estado)",
            "Frota de agentes com status online/offline/manutenção, SO, versão, último contato, usuário logado e reinício pendente.",
            ["clientId", "clientName", "siteId", "siteName", "agentId", "hostname", "displayName",
             "automaticLabels", "status", "maintenance", "maintenanceReason",
             "osName", "osVersion", "agentVersion", "commitHash",
             "lastIpAddress", "loggedUser", "lastSeenAt",
             "zeroTouchPending", "pendingReboot", "pendingRebootReasons",
             "pendingRebootCheckedAt", "createdAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "status", "osName", "pendingReboot", "zeroTouchPending", "maintenance", "from", "to", "orderBy"],
            ("agentId", "Agente", "guid", true),
            ("hostname", "Hostname", "string", false),
            ("status", "Status", "string", false),
            ("osName", "SO", "string", false),
            ("osVersion", "Versão do SO", "string", false),
            ("agentVersion", "Versão do agente", "string", false),
            ("loggedUser", "Usuário logado", "string", false),
            ("lastSeenAt", "Último contato", "datetime", false),
            ("pendingReboot", "Reinício pendente", "boolean", false));

        Add("agentSensors", 29, "Sensores (estado e métricas)",
            "Estado corrente de cada sensor por agente/alvo: status, severidade, valor do canal primário, limites e última coleta.",
            ["clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname",
             "sensorId", "sensorName", "sensorKey", "sensorType", "target", "targetKey",
             "status", "severity", "primaryChannel", "primaryValue", "unit",
             "message", "consecutiveFailures", "totalRuns", "totalFailures",
             "warningThreshold", "criticalThreshold", "comparison", "lastRunAt", "lastStatusChangedAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "status", "severity", "sensorType", "from", "to"],
            ("agentId", "Agente", "guid", true),
            ("sensorId", "Sensor", "guid", false),
            ("sensorName", "Sensor", "string", false),
            ("sensorType", "Tipo", "string", false),
            ("status", "Status", "string", false),
            ("severity", "Severidade", "string", false),
            ("primaryValue", "Valor", "number", false),
            ("unit", "Unidade", "string", false),
            ("message", "Mensagem", "string", false),
            ("consecutiveFailures", "Falhas consecutivas", "number", false),
            ("warningThreshold", "Limiar de atenção", "number", false),
            ("criticalThreshold", "Limiar crítico", "number", false),
            ("lastRunAt", "Última coleta", "datetime", false));

        Add("ticketWorklogs", 30, "Apontamentos de Horas (Worklogs)",
            "Registros de tempo trabalhado nos chamados, com flag de faturamento, responsável e cliente.",
            ["id", "ticketId", "ticketTitle", "clientId", "clientName", "siteId", "siteName", "userId", "userName", "minutes", "description", "isBillable", "workDate", "createdAt"],
            ["ticketId", "clientId", "siteId"],
            ["siteId", "ticketId", "userId", "isBillable", "from", "to"],
            ("ticketId", "Chamado", "guid", true),
            ("ticketTitle", "Título do chamado", "string", false),
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("userName", "Técnico", "string", false),
            ("minutes", "Minutos", "number", false),
            ("isBillable", "Faturável", "boolean", false),
            ("workDate", "Data do trabalho", "datetime", false));

        Add("aiCostUsage", 31, "Uso e Tokens de IA",
            "Mensagens do chat de IA com consumo de tokens, latência, modelo e feedback.",
            ["id", "sessionId", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "role", "modelVersion", "tokensUsed", "latencyMs", "toolName", "feedbackScore", "createdAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "sessionId", "role", "modelVersion", "from", "to"],
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("role", "Papel", "string", false),
            ("modelVersion", "Modelo", "string", false),
            ("tokensUsed", "Tokens", "number", false),
            ("latencyMs", "Latência (ms)", "number", false),
            ("toolName", "Ferramenta", "string", false),
            ("feedbackScore", "Avaliação", "number", false));

        Add("technicianMetrics", 32, "Métricas de Técnicos",
            "Snapshots agregados de produtividade, SLA, reabertura e CSAT por técnico (segregados por cliente quando clientId estiver preenchido).",
            ["id", "userId", "clientId", "clientName", "userName", "windowDays", "computedAt", "assignedTotal", "resolvedTotal", "openNow", "avgFirstResponseMinutes", "avgResolutionMinutes", "p90ResolutionMinutes", "slaBreachRate", "reopenRate", "csatAverage", "csatRatedCount", "difficultyAverage"],
            ["userId", "clientId"],
            ["userId", "windowDays", "from", "to"],
            ("userId", "Técnico (ID)", "guid", true),
            ("clientName", "Cliente", "string", false),
            ("userName", "Nome do técnico", "string", false),
            ("windowDays", "Janela (dias)", "number", false),
            ("assignedTotal", "Total atribuídos", "number", false),
            ("resolvedTotal", "Total resolvidos", "number", false),
            ("openNow", "Abertos agora", "number", false),
            ("avgFirstResponseMinutes", "FRT médio (min)", "number", false),
            ("avgResolutionMinutes", "Resolução média (min)", "number", false),
            ("p90ResolutionMinutes", "Resolução P90 (min)", "number", false),
            ("slaBreachRate", "Taxa violação SLA", "number", false),
            ("reopenRate", "Taxa de reabertura", "number", false),
            ("csatAverage", "CSAT médio", "number", false),
            ("difficultyAverage", "Dificuldade média", "number", false));

        Add("remoteSessions", 33, "Sessões de Acesso Remoto",
            "Histórico de sessões de acesso remoto (tela, terminal, arquivos) com duração, consentimento e tráfego.",
            ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "userId", "userName", "ticketId", "kind", "status", "qualityProfile", "codec", "recordingEnabled", "consentRequired", "consentOutcome", "consentPolicySource", "durationSeconds", "framesSent", "bytesSent", "startedAt", "closedAt"],
            ["agentId", "clientId", "siteId", "ticketId"],
            ["siteId", "agentId", "userId", "ticketId", "status", "kind", "from", "to"],
            ("agentId", "Agente", "guid", true),
            ("ticketId", "Chamado", "guid", true),
            ("kind", "Tipo", "string", false),
            ("status", "Status", "string", false),
            ("recordingEnabled", "Gravação ativa", "boolean", false),
            ("consentRequired", "Consentimento exigido", "boolean", false),
            ("durationSeconds", "Duração (s)", "number", false),
            ("framesSent", "Frames enviados", "number", false),
            ("bytesSent", "Bytes enviados", "number", false),
            ("startedAt", "Iniciada em", "datetime", false),
            ("closedAt", "Encerrada em", "datetime", false));

        Add("ticketCsat", 34, "Satisfação dos Chamados (CSAT)",
            "Avaliações de satisfação registradas nos chamados com nota, comentário e responsável.",
            ["id", "ticketId", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "departmentId", "departmentName", "assignedToUserId", "assignedToUserName", "title", "priority", "rating", "ratingFeedback", "ratedBy", "ratedAt", "createdAt", "closedAt"],
            JoinAgentClientSite,
            ["siteId", "departmentId", "assignedToUserId", "minRating", "maxRating", "from", "to"],
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("departmentName", "Departamento", "string", false),
            ("assignedToUserName", "Responsável", "string", false),
            ("rating", "Nota (CSAT)", "number", false),
            ("ratingFeedback", "Comentário", "string", false),
            ("ratedBy", "Avaliado por", "string", false),
            ("ratedAt", "Avaliado em", "datetime", false));

        Add("agentBatteries", 35, "Baterias dos Agentes",
            "Estado e saúde das baterias de notebooks coletadas no inventário de hardware.",
            ["clientName", "siteName", "agentId", "agentHostname", "manufacturer", "model", "serialNumber", "chemistry", "state", "present", "onAc", "charging", "charged", "percentRemaining", "designedCapacityMAh", "maxCapacityMAh", "currentCapacityMAh", "healthPercent", "health", "cycleCount", "minutesUntilEmpty", "minutesToCharge", "collectedAt"],
            JoinAgent,
            ["siteId", "agentId", "health", "charging"],
            ("agentId", "Agente", "guid", true),
            ("present", "Presente", "boolean", false),
            ("onAc", "Na tomada", "boolean", false),
            ("charging", "Carregando", "boolean", false),
            ("charged", "Carregada", "boolean", false),
            ("percentRemaining", "Carga (%)", "number", false),
            ("designedCapacityMAh", "Capacidade projeto (mAh)", "number", false),
            ("maxCapacityMAh", "Capacidade máxima (mAh)", "number", false),
            ("currentCapacityMAh", "Capacidade atual (mAh)", "number", false),
            ("healthPercent", "Saúde (%)", "number", false),
            ("health", "Saúde", "string", false),
            ("cycleCount", "Ciclos", "number", false));

        Add("sensorRollups", 36, "Rollups de Sensores (Horário)",
            "Séries históricas horárias dos sensores por agente, alvo e canal.",
            ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "sensorId", "sensorName", "targetKey", "channel", "bucketStart", "avg", "min", "max", "last", "samples", "failures", "worstStatus"],
            JoinAgentClientSite,
            ["siteId", "agentId", "sensorId", "channel", "from", "to"],
            ("agentId", "Agente", "guid", true),
            ("sensorName", "Sensor", "string", false),
            ("channel", "Canal", "string", false),
            ("bucketStart", "Início da hora", "datetime", false),
            ("avg", "Média", "number", false),
            ("min", "Mínimo", "number", false),
            ("max", "Máximo", "number", false),
            ("last", "Último", "number", false),
            ("samples", "Amostras", "number", false),
            ("failures", "Falhas", "number", false),
            ("worstStatus", "Pior status", "string", false));

        Add("sensorEvents", 37, "Eventos de Sensores",
            "Transições de estado e falhas de execução registradas pelos sensores.",
            ["id", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "sensorId", "sensorName", "targetKey", "runId", "kind", "status", "severity", "previousStatus", "previousSeverity", "message", "exitCode", "occurredAt", "createdAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "sensorId", "status", "severity", "kind", "from", "to"],
            ("agentId", "Agente", "guid", true),
            ("sensorName", "Sensor", "string", false),
            ("kind", "Tipo de evento", "string", false),
            ("status", "Status", "string", false),
            ("severity", "Severidade", "string", false),
            ("exitCode", "Exit Code", "number", false),
            ("occurredAt", "Ocorrido em", "datetime", false));

        Add("autoTicketExecutions", 38, "Execuções de Auto-Ticket",
            "Auditoria das avaliações de regras de abertura automática de chamados.",
            ["id", "ruleId", "ruleName", "monitoringEventId", "clientId", "clientName", "siteId", "siteName", "agentId", "agentHostname", "decision", "reason", "createdTicketId", "dedupKey", "dedupHit", "evaluatedAt"],
            JoinAgentClientSite,
            ["siteId", "agentId", "ruleId", "decision", "dedupHit", "from", "to"],
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("agentId", "Agente (ID)", "guid", true),
            ("agentHostname", "Agente", "string", false),
            ("ruleName", "Regra", "string", false),
            ("decision", "Decisão", "string", false),
            ("dedupHit", "Deduplicado", "boolean", false),
            ("evaluatedAt", "Avaliado em", "datetime", false));

        Add("ticketApprovals", 39, "Aprovações de Chamados",
            "Solicitações de aprovação vinculadas a chamados, com status, aprovador e impacto no SLA.",
            ["id", "ticketId", "ticketTitle", "clientId", "clientName", "siteId", "siteName", "title", "reason", "status", "requestedByUserId", "approverUserId", "approverUserName", "decidedByUserId", "decidedByUserName", "decisionComment", "pauseSla", "blockCloseUntilApproved", "createdAt", "decidedAt"],
            ["ticketId", "clientId", "siteId"],
            ["siteId", "ticketId", "status", "approverUserId", "from", "to"],
            ("ticketId", "Chamado", "guid", true),
            ("clientName", "Cliente", "string", false),
            ("siteName", "Site", "string", false),
            ("status", "Status", "string", false),
            ("pauseSla", "Pausa SLA", "boolean", false),
            ("blockCloseUntilApproved", "Bloqueia fechamento", "boolean", false),
            ("decidedAt", "Decidido em", "datetime", false));

        Add("patchPolicies", 40, "Políticas de Patches",
            "Políticas de governança de patches por escopo (Global, Cliente, Site).",
            ["id", "scopeType", "scopeId", "clientId", "clientName", "siteId", "siteName", "enforcementMode", "autoApproveClassifications", "autoApproveSeverities", "autoInstallEnabled", "rebootPolicy", "rebootAllowed", "deferralDays", "deadlineDays", "sources", "allowThirdPartyApps", "maxInstallsPerRun", "hideDeniedUpdates", "updatedBy", "createdAt", "updatedAt"],
            JoinClientSite,
            ["siteId", "scopeType", "enforcementMode", "autoInstallEnabled"],
            ("scopeType", "Escopo", "string", false),
            ("enforcementMode", "Modo", "string", false),
            ("autoInstallEnabled", "Auto-instalação", "boolean", false),
            ("rebootPolicy", "Política de reinício", "string", false),
            ("rebootAllowed", "Reinício permitido", "boolean", false),
            ("deferralDays", "Deferral (dias)", "number", false),
            ("deadlineDays", "Deadline (dias)", "number", false),
            ("allowThirdPartyApps", "Apps de terceiros", "boolean", false),
            ("maxInstallsPerRun", "Máx. instalações/ciclo", "number", false),
            ("hideDeniedUpdates", "Ocultar recusados", "boolean", false));

        Add("assets", 41, "Ativos (CMDB)",
            "Ativos não-gerenciados, licenças, domínios, certificados e vencimentos.",
            ["id", "clientId", "siteId", "assetTag", "name", "category", "status", "manufacturer", "model", "serialNumber", "assignedToName", "warrantyExpiresAt", "expiresAt", "updatedAt"],
            JoinClientSite,
            ["siteId", "category", "status"],
            ("assetTag", "Tag", "string", false),
            ("name", "Nome", "string", false),
            ("category", "Categoria", "string", false),
            ("status", "Status", "string", false),
            ("expiresAt", "Vencimento", "datetime", false));

        Add("billingClosings", 42, "Fechamentos de Horas (Mini-PSA)",
            "Fechamentos mensais auditáveis de horas e contratos (mascarado em painéis públicos).",
            ["id", "clientId", "contractId", "periodYear", "periodMonth", "status", "totalWorkedMinutes", "billableMinutes", "includedConsumedMinutes", "bankConsumedMinutes", "packConsumedMinutes", "overageMinutes", "currency", "snapshotSha256", "lockedAt"],
            JoinClient,
            ["periodYear", "periodMonth", "status"],
            ("periodYear", "Ano", "number", false),
            ("periodMonth", "Mês", "number", false),
            ("status", "Status", "string", false),
            ("totalWorkedMinutes", "Trabalhado (min)", "number", false),
            ("overageMinutes", "Excedente (min)", "number", false));

        Add("networkDevices", 43, "Dispositivos de Rede (SNMP)",
            "Switches, firewalls, impressoras, nobreaks e hosts monitorados via probe SNMP/ICMP.",
            ["id", "clientId", "siteId", "name", "ipAddress", "category", "vendor", "model", "profileKey", "status", "lastLatencyMs", "packetLossPct", "uptimeSeconds", "lastSeenAt"],
            JoinClientSite,
            ["siteId", "category", "status"],
            ("name", "Nome", "string", false),
            ("ipAddress", "IP", "string", false),
            ("category", "Categoria", "string", false),
            ("status", "Status", "string", false),
            ("lastLatencyMs", "Latência (ms)", "number", false),
            ("packetLossPct", "Perda (%)", "number", false));

        Add("networkMetricRollups", 44, "Métricas de Rede (Rollups)",
            "Séries agregadas (1h/1d) de métricas SNMP, ICMP, tráfego e energia.",
            ["id", "networkDeviceId", "interfaceIndex", "metricKey", "granularity", "bucketStartUtc", "minVal", "avgVal", "maxVal", "sampleCount"],
            [],
            ["networkDeviceId", "metricKey", "granularity", "from", "to"],
            ("metricKey", "Métrica", "string", false),
            ("granularity", "Granularidade", "string", false),
            ("bucketStartUtc", "Janela", "datetime", false),
            ("avgVal", "Média", "number", false),
            ("maxVal", "Máximo", "number", false));

        Add("patchRings", 45, "Anéis de Patch",
            "Configuração e saúde dos anéis de distribuição de patches (Windows + Winget).",
            ["id", "scopeType", "clientId", "siteId", "name", "ringOrder", "isDefault", "deferralDays", "soakHours", "maxFailureRatePercent", "requireManualPromotion", "isActive", "updatedAt"],
            JoinClientSite,
            ["siteId", "scopeType", "isActive"],
            ("name", "Nome", "string", false),
            ("ringOrder", "Ordem", "number", false),
            ("soakHours", "Soak (h)", "number", false),
            ("isActive", "Ativo", "boolean", false));

        return BuildJoinCapabilities(items);
    }

    /// <summary>
    /// Gera as capacidades de join cruzando os datasets entre si.
    ///
    /// Antes esta lista era montada por dataset com <c>SourceKey == TargetKey == k</c>,
    /// ou seja, sempre k-&gt;k. Sem um par origem-&gt;destino a UI não tinha como
    /// montar join nenhum e exibia "não compartilha chaves com nenhum outro
    /// dataset" mesmo para pares que compartilham 'agentId' (ex: hw e sns).
    ///
    /// Agora, para cada par ordenado (A, B) com interseção de chaves não vazia,
    /// A recebe em JoinCapabilities uma entrada k-&gt;k para cada chave comum k que
    /// exista em A.Fields E em B.Fields. O teto de 200 sugestões acompanha
    /// ReportJoinCompatibilityBuilder.Build.
    /// </summary>
    private static IReadOnlyList<ReportDatasetCatalogItemDto> BuildJoinCapabilities(
        IReadOnlyList<ReportDatasetCatalogItemDto> items)
    {
        const int maxSuggestions = 200;

        // Chaves de join declaradas, filtradas pelos campos que o dataset
        // realmente expõe (ex: um dataset que expõe clientName em vez de clientId).
        var declaredKeys = items.ToDictionary(
            item => item.Key,
            item => item.Fields.ToHashSet(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

        var capabilities = items.ToDictionary(
            item => item.Key,
            _ => new List<ReportDatasetJoinCapabilityDto>(),
            StringComparer.OrdinalIgnoreCase);

        // Round-robin entre os datasets em vez de varrer na ordem do catalogo:
        // com o teto global, uma varredura sequencial consumia as 200 entradas
        // nos primeiros datasets e deixava os ultimos (ex: agentSensors, 29o)
        // sem NENHUMA capacidade — exatamente o sintoma relatado no wizard.
        var pending = new List<(ReportDatasetCatalogItemDto Source, ReportDatasetCatalogItemDto Target, string Key)>[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var source = items[i];
            var sourceFields = declaredKeys[source.Key];
            var candidates = new List<(ReportDatasetCatalogItemDto, ReportDatasetCatalogItemDto, string)>();

            for (var j = 0; j < items.Count; j++)
            {
                if (i == j)
                    continue;

                var target = items[j];
                var targetFields = declaredKeys[target.Key];

                foreach (var key in CommonJoinKeys(source, target))
                {
                    // A chave precisa existir nos campos dos DOIS lados.
                    if (sourceFields.Contains(key) && targetFields.Contains(key))
                        candidates.Add((source, target, key));
                }
            }

            pending[i] = candidates;
        }

        var total = 0;
        var rounds = pending.Length == 0 ? 0 : pending.Max(candidates => candidates.Count);
        for (var round = 0; round < rounds && total < maxSuggestions; round++)
        {
            for (var i = 0; i < pending.Length && total < maxSuggestions; i++)
            {
                if (round >= pending[i].Count)
                    continue;

                var (source, target, key) = pending[i][round];
                capabilities[source.Key].Add(new ReportDatasetJoinCapabilityDto(
                    SourceKey: key,
                    TargetKey: key,
                    JoinTypes: ["left", "inner"],
                    Description: $"Liga '{source.Name}' a '{target.Name}' pelo campo {key}"));

                total++;
            }
        }

        return items
            .Select(item => item with { JoinCapabilities = capabilities[item.Key] })
            .ToList()
            .AsReadOnly();
    }

    /// <summary>
    /// Chaves de join compartilhadas entre dois datasets: as declaradas em
    /// <c>joinKeys</c>/<c>IsJoinKey</c> que aparecem nos campos de ambos.
    /// </summary>
    private static IEnumerable<string> CommonJoinKeys(
        ReportDatasetCatalogItemDto source,
        ReportDatasetCatalogItemDto target)
    {
        var targetFields = target.Fields.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sourceKeys = source.FieldMetadata
            .Where(metadata => metadata.IsJoinKey && !string.IsNullOrWhiteSpace(metadata.Field))
            .Select(metadata => metadata.Field)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return sourceKeys.Where(targetFields.Contains);
    }

    private static string GetDefaultAlias(string key) => key switch
    {
        "softwareInventory" => "sw",
        "agentHardware" => "hw",
        "agentLabels" => "lbl",
        "agentSensors" => "sns",
        "automaticLabelRules" => "rule",
        "logs" => "log",
        "tickets" => "tk",
        "ticketAnswers" => "tkans",
        "configurationAudit" => "audit",
        "automationExecutions" => "auto",
        "agentInventoryComposite" => "inv",
        "agentMonitoringEvents" => "mon",
        "agentAlerts" => "alrt",
        "p2pTelemetry" => "p2p",
        "agentDisks" => "dsk",
        "networkAdapters" => "net",
        "listeningPorts" => "prt",
        "printers" => "prn",
        "softwareCatalog" => "swc",
        "automationScripts" => "scr",
        "appPackages" => "app",
        "ticketActivity" => "tka",
        "ticketEscalations" => "esc",
        "customFields" => "cf",
        "knowledgeBase" => "kb",
        "windowsUpdates" => "wu",
        "patchCompliance" => "pcomp",
        "patchApprovals" => "pappr",
        "patchApprovalAudit" => "paud",
        "agents" => "agt",
        "ticketWorklogs" => "twl",
        "aiCostUsage" => "aicu",
        "technicianMetrics" => "tmet",
        "remoteSessions" => "rses",
        "ticketCsat" => "csat",
        "agentBatteries" => "batt",
        "sensorRollups" => "srol",
        "sensorEvents" => "sevt",
        "autoTicketExecutions" => "ate",
        "ticketApprovals" => "tappr",
        "patchPolicies" => "ppol",
        "assets" => "ast",
        "billingClosings" => "bcls",
        "networkDevices" => "netdev",
        "networkMetricRollups" => "netmet",
        "patchRings" => "pring",
        _ => key[..Math.Min(3, key.Length)]
    };

    private static string FormatLabel(string field)
    {
        if (field.Length == 0) return field;
        var spaced = System.Text.RegularExpressions.Regex.Replace(field, "([a-z])([A-Z])", "$1 $2");
        return char.ToUpperInvariant(spaced[0]) + spaced[1..];
    }

    private static string InferDataType(string field) => field switch
    {
        var f when f.EndsWith("At", StringComparison.Ordinal) => "datetime",
        var f when f.EndsWith("AtUtc", StringComparison.Ordinal) => "datetime",
        var f when f.EndsWith("Date", StringComparison.Ordinal) => "date",
        var f when f.Contains("Count", StringComparison.Ordinal) => "number",
        var f when f.Contains("Bytes", StringComparison.Ordinal) => "number",
        var f when f.Contains("Size", StringComparison.Ordinal) => "number",
        var f when f.Contains("Memory", StringComparison.Ordinal) => "number",
        var f when f.Contains("Percent", StringComparison.Ordinal) => "number",
        var f when f.Contains("Cores", StringComparison.Ordinal) => "number",
        var f when f.Contains("Threads", StringComparison.Ordinal) => "number",
        var f when f.Contains("Frequency", StringComparison.Ordinal) => "number",
        var f when f.Contains("Tdp", StringComparison.Ordinal) => "number",
        var f when f.Contains("Speed", StringComparison.Ordinal) => "number",
        var f when f.Equals("port", StringComparison.OrdinalIgnoreCase) => "number",
        var f when f.Contains("Ghz", StringComparison.Ordinal) => "number",
        var f when f.Contains("Level", StringComparison.Ordinal) => "number",
        var f when f.Contains("Mbps", StringComparison.Ordinal) => "number",
        var f when f.Contains("Threshold", StringComparison.Ordinal) => "number",
        var f when f.Equals("metricValue", StringComparison.OrdinalIgnoreCase) => "number",
        var f when f.StartsWith("is", StringComparison.Ordinal) => "boolean",
        var f when f.StartsWith("has", StringComparison.Ordinal) => "boolean",
        var f when f.Contains("Enabled", StringComparison.Ordinal) => "boolean",
        var f when f.Contains("Breached", StringComparison.Ordinal) => "boolean",
        var f when f.Contains("Shared", StringComparison.Ordinal) => "boolean",
        var f when f.Contains("Default", StringComparison.Ordinal) => "boolean",
        var f when f.Equals("pendingReboot", StringComparison.OrdinalIgnoreCase) => "boolean",
        var f when f.Equals("requiresReboot", StringComparison.OrdinalIgnoreCase) => "boolean",
        var f when f.Equals("maintenance", StringComparison.OrdinalIgnoreCase) => "boolean",
        var f when f.Equals("zeroTouchPending", StringComparison.OrdinalIgnoreCase) => "boolean",
        var f when f.Equals("isPending", StringComparison.OrdinalIgnoreCase) => "boolean",
        var f when f.Equals("isInstalled", StringComparison.OrdinalIgnoreCase) => "boolean",
        var f when f.Equals("isHidden", StringComparison.OrdinalIgnoreCase) => "boolean",
        var f when f.EndsWith("Id", StringComparison.Ordinal) => "guid",
        _ => "string"
    };

    private static string InferFilterType(string filter) => filter switch
    {
        "from" or "to" => "date",
        "severity" or "status" or "state" or "scanStatus" or "approvalState"
            or "action" or "scopeType" or "changeType" or "kind" or "decision"
            or "enforcementMode" or "role" => "enum",
        "port" or "threshold" or "escalationLevel" or "windowDays"
            or "minRating" or "maxRating" => "number",
        "pendingReboot" or "onlyPending" or "onlyWithPending" or "zeroTouchPending"
            or "maintenance" or "isBillable" or "charging" or "dedupHit"
            or "autoInstallEnabled" => "boolean",
        "orderBy" => "enum",
        "kb" or "updateKey" or "changedBy" or "osName" => "string",
        var f when f.EndsWith("Id", StringComparison.Ordinal) => "guid",
        _ => "string"
    };
}