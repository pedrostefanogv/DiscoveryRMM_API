using Discovery.Core.Enums;

namespace Discovery.Core.Configuration;

/// <summary>
/// Mapeamento de perfis de qualidade para parâmetros concretos de captura.
/// Define FPS alvo, escala de redimensionamento e níveis de compressão por codec.
/// </summary>
public static class QualityProfileMapping
{
    /// <summary>
    /// Retorna os parâmetros de captura para um perfil de qualidade.
    /// </summary>
    /// <param name="profile">Perfil de qualidade.</param>
    /// <returns>Tupla (fps, scalePercent 1-100, jpegQuality 1-100, webpQuality 1-100).</returns>
    public static (int Fps, int ScalePercent, int JpegQuality, int WebpQuality) GetParameters(QualityProfile profile) => profile switch
    {
        // ScalePercent SEMPRE 100: a resolução é a nativa do monitor.
        // O viewer redimensiona via CSS para caber na janela do navegador.
        // Unlimited: Fps 0 = sem limite (captura o mais rápido possível).
        // Qualidades alinhadas à escada do modo AUTO: 10 a 90, de 10 em 10
        // (não existem mais valores fora da grade — ex. 92, 75, 25).
        QualityProfile.Ultra => (30, 100, 90, 90),
        QualityProfile.Fast => (20, 100, 80, 80),
        QualityProfile.High => (15, 100, 70, 70),
        QualityProfile.Medium => (12, 100, 60, 60),
        QualityProfile.Low => (5, 100, 40, 40),
        QualityProfile.UltraLow => (2, 100, 30, 30),
        QualityProfile.Unlimited => (0, 100, 80, 80),
        _ => (15, 100, 70, 70)
    };

    /// <summary>
    /// Retorna label descritiva para exibição na UI.
    /// </summary>
    public static string GetLabel(QualityProfile profile) => profile switch
    {
        QualityProfile.Ultra => "Ultra (30 FPS, escala 100%, JPEG 90%)",
        QualityProfile.Fast => "Rápido (20 FPS, escala 100%, JPEG 80%)",
        QualityProfile.High => "Alta (15 FPS, escala 100%, JPEG 70%)",
        QualityProfile.Medium => "Média (12 FPS, escala 100%, JPEG 60%)",
        QualityProfile.Low => "Baixa (5 FPS, escala 100%, JPEG 40%)",
        QualityProfile.UltraLow => "Mínima (2 FPS, escala 100%, JPEG 30%)",
        QualityProfile.Unlimited => "Sem limite (FPS máximo, JPEG 80%)",
        _ => "Desconhecido"
    };

    /// <summary>
    /// Valida se codec é compatível com o transporte.
    ///
    /// WebRTC e NATS suportam tanto vídeo H.264/AV1 (RTP no WebRTC e HVID/WebCodecs
    /// no NATS) quanto frames/tiles WebP e JPEG (fallback e dirty-rect).
    /// HTTP suporta apenas WebP e JPEG.
    /// </summary>
    public static bool IsCodecValidForTransport(RemoteCodec codec, RemoteTransport transport) => (codec, transport) switch
    {
        (RemoteCodec.Jpeg or RemoteCodec.WebP, RemoteTransport.Webrtc or RemoteTransport.Nats or RemoteTransport.Http) => true,
        (RemoteCodec.H264 or RemoteCodec.Av1, RemoteTransport.Webrtc or RemoteTransport.Nats) => true,
        _ => false
    };
}
