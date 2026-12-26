namespace Discovery.Core.Enums;

/// <summary>
/// Codec de compressão de vídeo para o stream de tela.
/// </summary>
public enum RemoteCodec
{
    Jpeg = 0,
    WebP = 1,

    /// <summary>
    /// H.264/AVC (HW Media Foundation / NVENC / AMF / QSV ou SW OpenH264) sobre
    /// WebRTC RTP ou NATS HVID/WebCodecs. Valor numérico (2) preservado para
    /// compatibilidade com sessões/gravações persistidas.
    /// </summary>
    H264 = 2,

    /// <summary>
    /// AV1 (HW) sobre WebRTC RTP ou NATS HVID/WebCodecs.
    /// </summary>
    Av1 = 3
}
