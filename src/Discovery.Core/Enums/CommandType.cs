namespace Discovery.Core.Enums;

public enum CommandType
{
    Shell = 0,
    PowerShell = 1,
    Script = 2,
    FileTransfer = 3,
    SystemInfo = 4,
    Restart = 5,
    Shutdown = 6,
    Update = 7,
    RemoteDebug = 8,
    ShowPsadtAlert = 9,
    Notification = 10,
    WakeOnLan = 11,
    RemoteSessionStart = 12,
    RemoteSessionStop = 13,
    RemoteSessionQuality = 14,
    RecordingStart = 15,
    RecordingStop = 16,
    P2pPreload = 17,
    // Controle de inicialização e tarefas agendadas (detalhe do agent)
    StartupItem = 18,
    ScheduledTask = 19,
    // Atualização de software instalado a partir do inventário (detalhe do
    // agent). Delegada ao fluxo nativo de pacotes do agent (winget/choco),
    // aproveitando P2P e switches silenciosos do catálogo.
    SoftwareUpdate = 20,
    // Desinstalação de software instalado a partir do inventário. O agent
    // resolve a estratégia: gerenciador de pacotes → MSI (ProductCode) →
    // UninstallString do registro.
    SoftwareUninstall = 21,
    // Descomissionamento remoto: o agent se desinstala da máquina (uninstaller
    // NSIS silencioso). Disparado ao mover o agente para a lixeira quando ele
    // está online — a remoção local é irreversível.
    DecommissionAgent = 22,

    // Convite de chat de suporte vinculado a um chamado: exibe um modal de
    // confirmação na máquina; o aceite abre uma janela dedicada do chat.
    // Somente o atendente (user-auth) dispara este comando.
    TicketChatInvite = 23,

    // Gerenciador de patches do Windows (WUA): scan, instalação seletiva,
    // hide/unhide e aplicação/rollback de política de Windows Update.
    WindowsUpdate = 24,

    // Instalação de um aplicativo do catálogo da loja (winget/choco/custom) que
    // ainda não existe na máquina. Disparada pela aba Aplicativos do detalhe do
    // agent; o pacote é identificado pelo payload (não há inventário prévio).
    SoftwareInstall = 25,

    // Sensores: pede ao agent para executar agora um conjunto de sensores
    // (payload { sensorIds?: string[], forceSync?: bool }). Disparado pela aba
    // "Sensores" do detalhe do agente.
    RunSensors = 26,

    // Comando genérico de energia: o verbo vai no campo "action" do payload.
    // Expõe "restart-firmware" (setup do firmware/BIOS, exclusivo de boot UEFI),
    // "restart-advanced" (Opções Avançadas de inicialização / WinRE), "cancel"
    // (cancela energia pendente) e "lock" (bloqueia a sessão). Novos modos
    // (modo de segurança, hibernar, logoff, etc.) entram como novos verbos
    // neste mesmo tipo, sem novo CommandType.
    PowerAction = 27,

    // Recuperação de fábrica do agente: o agente apaga toda a configuração
    // local (ProgramData/Discovery) e o cache de artefatos P2P
    // (Windows/Temp/Discovery), PRESERVANDO apenas o token de comunicação com
    // a API e o endereço do servidor, e reinicia o próprio serviço para
    // recarregar tudo do zero (recriar banco, refazer enrollment mTLS).
    //
    // Não é um verbo de PowerAction: é uma ação destrutiva que derruba o
    // próprio canal de comando, então não pode ser inferida de um verbo dentro
    // de um comando genérico. Tampouco reinicia o sistema operacional — apenas
    // o serviço do agente —, por isso NÃO entra em CommandRedeliveryGuard
    // .IsPowerCommand nem em PowerCommandResultClassifier (a reentrega precisa
    // voltar a tentar caso o serviço não suba).
    Recovery = 28,

    // Probe SNMP/Rede: descoberta LAN sob demanda no site ativo.
    NetworkProbeDiscover = 29
}
