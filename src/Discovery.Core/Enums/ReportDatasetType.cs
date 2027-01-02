namespace Discovery.Core.Enums;

public enum ReportDatasetType
{
    SoftwareInventory = 0,
    Logs = 1,
    ConfigurationAudit = 2,
    Tickets = 3,
    AgentHardware = 4,
    AgentInventoryComposite = 5,
    AgentLabels = 6,
    AutomaticLabelRules = 7,
    AutomationExecutions = 8,
    AgentMonitoringEvents = 9,
    AgentAlerts = 10,
    P2pTelemetry = 11,
    AgentDisks = 12,
    NetworkAdapters = 13,
    ListeningPorts = 14,
    Printers = 15,
    SoftwareCatalog = 16,
    AutomationScripts = 17,
    AppPackages = 18,
    TicketActivity = 19,
    TicketEscalations = 20,
    CustomFields = 21,
    KnowledgeBase = 22,
    TicketAnswers = 23,
    // Gerenciador de Patches do Windows (WUA) e fontes correlatas.
    WindowsUpdates = 24,
    PatchCompliance = 25,
    PatchApprovals = 26,
    PatchApprovalAudit = 27,
    // Inventário/estado dos agentes (fonte que faltava para relatórios de frota).
    Agents = 28,
    // Sensores de monitoramento: estado corrente por agente/sensor/alvo.
    AgentSensors = 29,
    // Datasets estendidos (Fase 3): worklogs, IA, métricas, acesso remoto, CSAT, baterias, sensores históricos, auto-ticket, aprovações e políticas de patch.
    TicketWorklogs = 30,
    AiCostUsage = 31,
    TechnicianMetrics = 32,
    RemoteSessions = 33,
    TicketCsat = 34,
    AgentBatteries = 35,
    SensorRollups = 36,
    SensorEvents = 37,
    AutoTicketExecutions = 38,
    TicketApprovals = 39,
    PatchPolicies = 40,
    // Ondas 1-3: CMDB, Mini-PSA, SNMP/Rede e Patch em Anéis.
    Assets = 41,
    BillingClosings = 42,
    NetworkDevices = 43,
    NetworkMetricRollups = 44,
    PatchRings = 45
}
