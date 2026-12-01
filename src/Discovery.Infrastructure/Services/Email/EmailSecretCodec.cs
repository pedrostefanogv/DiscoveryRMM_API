using Discovery.Core.Interfaces.Security;
using Discovery.Core.ValueObjects;

namespace Discovery.Infrastructure.Services.Email;

/// <summary>
/// Cifra/decifra os três segredos do subsistema de e-mail que moram em colunas
/// PRÓPRIAS (<c>email_username_encrypted</c>, <c>email_password_encrypted</c>,
/// <c>email_api_token_encrypted</c>) nos três níveis de configuração.
///
/// Por que um codec em vez de espalhar <see cref="ISecretProtector"/> pelos
/// chamadores: são 3 colunas × 3 níveis = 9 pontos de leitura/escrita. Sem um
/// ponto único, é questão de tempo até alguém gravar em claro numa coluna (o
/// valor continua "funcionando" em desenvolvimento e só aparece como vazamento
/// na auditoria) ou esquecer de decifrar num caminho de leitura e o AUTH do SMTP
/// passar a falhar com a senha cifrada.
///
/// O <see cref="ISecretProtector"/> real já é idempotente no Protect (quem chama
/// não precisa checar) e tolerante no UnprotectOrSelf — este codec apenas
/// centraliza a regra "vazio = sem segredo" e mantém a simetria.
/// </summary>
public sealed class EmailSecretCodec
{
    private readonly ISecretProtector _protector;

    public EmailSecretCodec(ISecretProtector protector) => _protector = protector;

    /// <summary>
    /// Cifra um valor de segredo. Vazio/nulo continua vazio/nulo — "sem segredo"
    /// é um estado legítimo e não pode virar string cifrada de string vazia
    /// (isso faria o app achar que existe um segredo configurado).
    /// Valor já cifrado passa intacto, para o caminho de "salvar de novo sem
    /// tocar no campo" não cifrar duas vezes.
    /// </summary>
    public string? Protect(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
            return null;

        return _protector.IsProtected(plaintext) ? plaintext : _protector.Protect(plaintext);
    }

    /// <summary>
    /// Decifra um valor lido do banco. Tolerante por design
    /// (<see cref="ISecretProtector.UnprotectOrSelf"/>): um valor gravado ANTES
    /// de a criptografia existir — ou com uma chave que não está mais disponível
    /// neste host — volta como está, em vez de lançar e derrubar o envio de
    /// e-mail inteiro. O SMTP então falha com "usuário/senha recusados", que é um
    /// diagnóstico bem mais útil do que uma exceção de criptografia.
    /// </summary>
    public string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
            return null;

        return _protector.UnprotectOrSelf(protectedValue);
    }

    /// <summary>Alias explícito do comportamento tolerante, para o código que quiser deixar a intenção clara.</summary>
    public string? UnprotectOrSelf(string? value) => Unprotect(value);

    /// <summary>
    /// Aplica os segredos cifrados do banco sobre o BLOB já decifrado, montando o
    /// <see cref="EmailSettings"/> que o envio consome.
    ///
    /// Os segredos VENCEM o que estiver no BLOB: por contrato o JSONB nunca
    /// contém senha/token, mas se um blob legado (ou um import manual) trouxer
    /// algo, a coluna cifrada é a fonte de verdade — é ela que o operador edita.
    /// </summary>
    public EmailSettings ApplyToSettings(
        EmailSettings settings,
        string? usernameEncrypted,
        string? passwordEncrypted,
        string? apiTokenEncrypted)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var username = Unprotect(usernameEncrypted);
        var password = Unprotect(passwordEncrypted);
        var apiToken = Unprotect(apiTokenEncrypted);

        return settings with
        {
            Username = string.IsNullOrWhiteSpace(username) ? settings.Username : username,
            Password = string.IsNullOrWhiteSpace(password) ? settings.Password : password,
            ApiToken = string.IsNullOrWhiteSpace(apiToken) ? settings.ApiToken : apiToken,
        };
    }
}
