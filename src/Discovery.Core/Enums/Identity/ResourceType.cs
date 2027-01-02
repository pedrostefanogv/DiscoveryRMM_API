namespace Discovery.Core.Enums.Identity;

public enum ResourceType
{
    Agents,
    Tickets,
    Clients,
    Sites,
    Reports,
    ServerConfig,
    ClientConfig,
    SiteConfig,
    Users,
    Automation,
    Deployment,
    KnowledgeBase,
    AiChat,
    AppStore,
    Logs,
    Dashboard,
    RemoteDebug,
    // Recursos de configuração de suporte (criados para permitir RBAC real nos
    // controllers de workflow/SLA/departamentos, que antes só exigiam login).
    Workflow,
    Sla,
    Departments,
    // Gerenciador de patches do Windows (inventário WUA, aprovações, instalação).
    Patches,
    // Sensores de monitoramento (estado + métricas + gráficos). Recurso próprio
    // para não misturar com Automation (execução) nem Logs (leitura de eventos).
    Sensors,
    // Operações sobre a sessão remota em si (hoje: Execute = preemptar a sessão de
    // OUTRO técnico). Recurso separado de Agents porque abrir a própria sessão e
    // derrubar a de um colega são privilégios de risco bem diferente.
    RemoteSession,

    // Editor de Registro do Windows (aba "Registro" do acesso remoto).
    // Recurso próprio porque LER o registro (diagnóstico frequente, baixo risco)
    // e ALTERAR (risco de quebrar o SO) são privilégios diferentes: View e
    // Execute são concedidos separadamente no RBAC.
    Registry,

    // Central de Arquivos S3 (portal público /download, links temporários e aba Arquivos do agent).
    Files,

    // Chat de suporte humano (atendente ↔ pessoa atendida e apoio interno).
    // Separado de Tickets para permitir apoiar a conversa sem dar acesso ao
    // chamado nem exigir Users.View para escolher um colaborador.
    SupportChat,

    // Configuração de SSO e usuários do Portal do Cliente (por cliente).
    ClientPortalSso,

    // Painéis de Monitoramento / Wallboards em TVs com pareamento QR Code.
    Displays,

    // CMDB (ativos não-gerenciados, licenças, domínios, certificados, QR Code).
    Assets,

    // Mini-PSA (contratos, pacotes de horas, banco de horas e fechamento financeiro).
    Billing,

    // Monitoramento Agentless / SNMP / Probe de Rede (Onda 3).
    NetworkDevices
}
