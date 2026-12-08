using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using Discovery.Core.ValueObjects;

namespace Discovery.Core.Helpers;

/// <summary>
/// Validação e normalização canônica de <see cref="BrandingSettings"/>.
///
/// Invariante SSRF: este validador NUNCA realiza requisições HTTP externas para
/// URLs de branding; apenas valida sintaxe e esquemas permitidos antes da persistência.
/// </summary>
public static partial class BrandingSettingsValidator
{
    public const int MaxApplicationNameLength = 80;
    public const int MaxUrlLength = 500;
    public const int MaxCompanyNameLength = 120;
    public const int MaxCompanyWebsiteLength = 255;
    public const int MaxSupportEmailLength = 254;
    public const int MaxLoginSubtitleLength = 160;
    public const int MaxLoginFooterTextLength = 200;

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^/api/v1/public/branding/assets/(logo-light|logo-dark|favicon)(\?v=[a-zA-Z0-9_-]{1,64})?$", RegexOptions.CultureInvariant)]
    private static partial Regex InternalBrandingAssetPathRegex();

    public static (bool IsValid, BrandingSettings Normalized, string[] Errors) ValidateAndNormalize(BrandingSettings? settings)
    {
        if (settings is null)
            return (true, new BrandingSettings(), []);

        var errors = new List<string>();

        var applicationName = ValidateRequiredText(
            settings.ApplicationName,
            "ApplicationName",
            MaxApplicationNameLength,
            "ApplicationName não pode ser vazio.",
            errors);

        var primaryColor = ValidateRequiredHex(
            settings.PrimaryColor,
            "PrimaryColor",
            BrandingSettings.DefaultPrimaryColor,
            errors);

        var secondaryColor = ValidateRequiredHex(
            settings.SecondaryColor,
            "SecondaryColor",
            BrandingSettings.DefaultSecondaryColor,
            errors);

        var sidebarColor = ValidateOptionalHex(settings.SidebarColor, "SidebarColor", errors);
        var headerColor = ValidateOptionalHex(settings.HeaderColor, "HeaderColor", errors);

        var logoUrl = ValidateAssetOrExternalUrl(settings.LogoUrl, "LogoUrl", errors);
        var logoLightUrl = ValidateAssetOrExternalUrl(settings.LogoLightUrl, "LogoLightUrl", errors);
        var logoDarkUrl = ValidateAssetOrExternalUrl(settings.LogoDarkUrl, "LogoDarkUrl", errors);
        var faviconUrl = ValidateAssetOrExternalUrl(settings.FaviconUrl, "FaviconUrl", errors);

        var companyName = ValidateOptionalText(settings.CompanyName, "CompanyName", MaxCompanyNameLength, errors);
        var companyWebsite = ValidateExternalHttpUrl(settings.CompanyWebsite, "CompanyWebsite", MaxCompanyWebsiteLength, errors);
        var supportEmail = ValidateSupportEmail(settings.SupportEmail, errors);
        var loginSubtitle = ValidateOptionalText(settings.LoginSubtitle, "LoginSubtitle", MaxLoginSubtitleLength, errors);
        var loginFooterText = ValidateOptionalText(settings.LoginFooterText, "LoginFooterText", MaxLoginFooterTextLength, errors);

        var normalized = new BrandingSettings
        {
            ApplicationName = applicationName,
            LogoUrl = logoUrl,
            LogoLightUrl = logoLightUrl,
            LogoDarkUrl = logoDarkUrl,
            FaviconUrl = faviconUrl,
            PrimaryColor = primaryColor,
            SecondaryColor = secondaryColor,
            SidebarColor = sidebarColor,
            HeaderColor = headerColor,
            CompanyName = companyName,
            CompanyWebsite = companyWebsite,
            SupportEmail = supportEmail,
            LoginSubtitle = loginSubtitle,
            LoginFooterText = loginFooterText,
            ShowLoginFeatureCards = settings.ShowLoginFeatureCards,
        };

        return (errors.Count == 0, normalized, errors.ToArray());
    }

    public static bool TryParseAndNormalize(
        string? json,
        out BrandingSettings normalized,
        out string[] errors)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            normalized = new BrandingSettings();
            errors = [];
            return true;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            normalized = new BrandingSettings();
            errors = [$"JSON inválido: {ex.Message}"];
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                normalized = new BrandingSettings();
                errors = ["BrandingSettingsJson deve ser um objeto JSON."];
                return false;
            }

            var parseErrors = new List<string>();
            var props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in document.RootElement.EnumerateObject())
                props[prop.Name] = prop.Value;

            var candidate = new BrandingSettings
            {
                ApplicationName = ReadRequiredStringOrDefault(props, "applicationName", BrandingSettings.DefaultApplicationName, parseErrors),
                LogoUrl = ReadOptionalString(props, "logoUrl", parseErrors),
                LogoLightUrl = ReadOptionalString(props, "logoLightUrl", parseErrors),
                LogoDarkUrl = ReadOptionalString(props, "logoDarkUrl", parseErrors),
                FaviconUrl = ReadOptionalString(props, "faviconUrl", parseErrors),
                PrimaryColor = ReadRequiredStringOrDefault(props, "primaryColor", BrandingSettings.DefaultPrimaryColor, parseErrors),
                SecondaryColor = ReadRequiredStringOrDefault(props, "secondaryColor", BrandingSettings.DefaultSecondaryColor, parseErrors),
                SidebarColor = ReadOptionalString(props, "sidebarColor", parseErrors),
                HeaderColor = ReadOptionalString(props, "headerColor", parseErrors),
                CompanyName = ReadOptionalString(props, "companyName", parseErrors),
                CompanyWebsite = ReadOptionalString(props, "companyWebsite", parseErrors),
                SupportEmail = ReadOptionalString(props, "supportEmail", parseErrors),
                LoginSubtitle = ReadOptionalString(props, "loginSubtitle", parseErrors),
                LoginFooterText = ReadOptionalString(props, "loginFooterText", parseErrors),
                ShowLoginFeatureCards = ReadOptionalBool(props, "showLoginFeatureCards", defaultValue: true, parseErrors),
            };

            var (isValid, validated, validationErrors) = ValidateAndNormalize(candidate);
            var combinedErrors = parseErrors.Concat(validationErrors).Distinct(StringComparer.Ordinal).ToArray();

            normalized = validated;
            errors = combinedErrors;
            return isValid && combinedErrors.Length == 0;
        }
    }

    public static BrandingSettings DeserializeNormalized(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new BrandingSettings();

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return new BrandingSettings();

            var props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in document.RootElement.EnumerateObject())
                props[prop.Name] = prop.Value;

            var candidate = new BrandingSettings
            {
                ApplicationName = SafeReadString(props, "applicationName") is { } app && !string.IsNullOrWhiteSpace(app)
                    ? app
                    : BrandingSettings.DefaultApplicationName,
                LogoUrl = SafeReadString(props, "logoUrl"),
                LogoLightUrl = SafeReadString(props, "logoLightUrl"),
                LogoDarkUrl = SafeReadString(props, "logoDarkUrl"),
                FaviconUrl = SafeReadString(props, "faviconUrl"),
                PrimaryColor = NormalizeHexOrNull(SafeReadString(props, "primaryColor")) ?? BrandingSettings.DefaultPrimaryColor,
                SecondaryColor = NormalizeHexOrNull(SafeReadString(props, "secondaryColor")) ?? BrandingSettings.DefaultSecondaryColor,
                SidebarColor = NormalizeHexOrNull(SafeReadString(props, "sidebarColor")),
                HeaderColor = NormalizeHexOrNull(SafeReadString(props, "headerColor")),
                CompanyName = SafeReadString(props, "companyName"),
                CompanyWebsite = SafeReadString(props, "companyWebsite"),
                SupportEmail = SafeReadString(props, "supportEmail"),
                LoginSubtitle = SafeReadString(props, "loginSubtitle"),
                LoginFooterText = SafeReadString(props, "loginFooterText"),
                ShowLoginFeatureCards = SafeReadBool(props, "showLoginFeatureCards", defaultValue: true),
            };

            var (_, normalized, errors) = ValidateAndNormalize(candidate);
            if (errors.Length == 0)
                return normalized;

            // Fallback campo a campo caso algum valor legado armazenado seja inválido.
            return new BrandingSettings
            {
                ApplicationName = IsValidText(candidate.ApplicationName, MaxApplicationNameLength)
                    ? candidate.ApplicationName.Trim()
                    : BrandingSettings.DefaultApplicationName,
                LogoUrl = IsSafeAssetOrExternalUrl(candidate.LogoUrl) ? candidate.LogoUrl!.Trim() : null,
                LogoLightUrl = IsSafeAssetOrExternalUrl(candidate.LogoLightUrl) ? candidate.LogoLightUrl!.Trim() : null,
                LogoDarkUrl = IsSafeAssetOrExternalUrl(candidate.LogoDarkUrl) ? candidate.LogoDarkUrl!.Trim() : null,
                FaviconUrl = IsSafeAssetOrExternalUrl(candidate.FaviconUrl) ? candidate.FaviconUrl!.Trim() : null,
                PrimaryColor = NormalizeHexOrNull(candidate.PrimaryColor) ?? BrandingSettings.DefaultPrimaryColor,
                SecondaryColor = NormalizeHexOrNull(candidate.SecondaryColor) ?? BrandingSettings.DefaultSecondaryColor,
                SidebarColor = NormalizeHexOrNull(candidate.SidebarColor),
                HeaderColor = NormalizeHexOrNull(candidate.HeaderColor),
                CompanyName = IsValidText(candidate.CompanyName, MaxCompanyNameLength) ? candidate.CompanyName!.Trim() : null,
                CompanyWebsite = IsSafeExternalHttpUrl(candidate.CompanyWebsite) ? candidate.CompanyWebsite!.Trim() : null,
                SupportEmail = IsValidEmail(candidate.SupportEmail) ? candidate.SupportEmail!.Trim() : null,
                LoginSubtitle = IsValidText(candidate.LoginSubtitle, MaxLoginSubtitleLength) ? candidate.LoginSubtitle!.Trim() : null,
                LoginFooterText = IsValidText(candidate.LoginFooterText, MaxLoginFooterTextLength) ? candidate.LoginFooterText!.Trim() : null,
                ShowLoginFeatureCards = candidate.ShowLoginFeatureCards,
            };
        }
        catch (JsonException)
        {
            return new BrandingSettings();
        }
    }

    public static string ToCanonicalJson(BrandingSettings settings)
    {
        var (_, normalized, _) = ValidateAndNormalize(settings);
        return JsonSerializer.Serialize(normalized, CanonicalJsonOptions);
    }

    public static string? NormalizeHexOrNull(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (!HexColorRegex().IsMatch(trimmed))
            return null;

        if (trimmed.Length == 4)
        {
            var r = char.ToLowerInvariant(trimmed[1]);
            var g = char.ToLowerInvariant(trimmed[2]);
            var b = char.ToLowerInvariant(trimmed[3]);
            return $"#{r}{r}{g}{g}{b}{b}";
        }

        return trimmed.ToLowerInvariant();
    }

    public static bool IsSafeAssetOrExternalUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxUrlLength || ContainsControlChars(trimmed) || trimmed.Contains('\\'))
            return false;

        if (InternalBrandingAssetPathRegex().IsMatch(trimmed))
            return true;

        return IsSafeExternalHttpUrlCore(trimmed);
    }

    public static bool IsSafeExternalHttpUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxCompanyWebsiteLength || ContainsControlChars(trimmed) || trimmed.Contains('\\'))
            return false;

        return IsSafeExternalHttpUrlCore(trimmed);
    }

    private static bool IsSafeExternalHttpUrlCore(string trimmed)
    {
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            return false;

        if (trimmed.Any(char.IsWhiteSpace) || trimmed.IndexOfAny(['"', '\'', '<', '>']) >= 0)
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(uri.Host) && uri.HostNameType != UriHostNameType.Unknown;
    }

    public static bool IsValidEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxSupportEmailLength || ContainsControlChars(trimmed))
            return false;

        if (trimmed.Any(char.IsWhiteSpace))
            return false;

        if (!MailAddress.TryCreate(trimmed, out var address) ||
            !string.Equals(address.Address, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var atIndex = trimmed.IndexOf('@');
        if (atIndex <= 0 || atIndex == trimmed.Length - 1)
            return false;

        var domain = trimmed[(atIndex + 1)..];
        return domain.Contains('.') &&
               !domain.StartsWith('.') &&
               !domain.EndsWith('.') &&
               !domain.Contains("..", StringComparison.Ordinal);
    }

    private static bool IsValidText(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        return trimmed.Length <= maxLength && !ContainsControlChars(trimmed);
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return true;
        }
        return false;
    }

    private static string ValidateRequiredText(
        string? raw,
        string fieldName,
        int maxLength,
        string emptyError,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            errors.Add(emptyError);
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (ContainsControlChars(trimmed))
            errors.Add($"{fieldName} contém caracteres de controle inválidos.");
        if (trimmed.Length > maxLength)
            errors.Add($"{fieldName} não pode exceder {maxLength} caracteres.");

        return trimmed;
    }

    private static string? ValidateOptionalText(
        string? raw,
        string fieldName,
        int maxLength,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (ContainsControlChars(trimmed))
            errors.Add($"{fieldName} contém caracteres de controle inválidos.");
        if (trimmed.Length > maxLength)
            errors.Add($"{fieldName} não pode exceder {maxLength} caracteres.");

        return trimmed;
    }

    private static string ValidateRequiredHex(
        string? raw,
        string fieldName,
        string fallback,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            errors.Add($"{fieldName} deve ser uma cor hexadecimal válida (#RGB ou #RRGGBB).");
            return fallback;
        }

        var normalized = NormalizeHexOrNull(raw);
        if (normalized is null)
        {
            errors.Add($"{fieldName} deve ser uma cor hexadecimal válida (#RGB ou #RRGGBB).");
            return fallback;
        }

        return normalized;
    }

    private static string? ValidateOptionalHex(string? raw, string fieldName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var normalized = NormalizeHexOrNull(raw);
        if (normalized is null)
        {
            errors.Add($"{fieldName} deve ser uma cor hexadecimal válida (#RGB ou #RRGGBB).");
            return null;
        }

        return normalized;
    }

    private static string? ValidateAssetOrExternalUrl(string? raw, string fieldName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxUrlLength)
        {
            errors.Add($"{fieldName} não pode exceder {MaxUrlLength} caracteres.");
            return null;
        }

        if (!IsSafeAssetOrExternalUrl(trimmed))
        {
            errors.Add($"{fieldName} deve ser uma URL https://, http:// ou caminho interno de ativo de branding válido.");
            return null;
        }

        return trimmed;
    }

    private static string? ValidateExternalHttpUrl(string? raw, string fieldName, int maxLength, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.Length > maxLength)
        {
            errors.Add($"{fieldName} não pode exceder {maxLength} caracteres.");
            return null;
        }

        if (!IsSafeExternalHttpUrl(trimmed))
        {
            errors.Add($"{fieldName} deve ser uma URL https:// ou http:// válida.");
            return null;
        }

        return trimmed;
    }

    private static string? ValidateSupportEmail(string? raw, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxSupportEmailLength)
        {
            errors.Add($"SupportEmail não pode exceder {MaxSupportEmailLength} caracteres.");
            return null;
        }

        if (!IsValidEmail(trimmed))
        {
            errors.Add("SupportEmail deve ser um endereço de e-mail válido.");
            return null;
        }

        return trimmed;
    }

    private static string ReadRequiredStringOrDefault(
        Dictionary<string, JsonElement> props,
        string key,
        string defaultValue,
        List<string> errors)
    {
        if (!props.TryGetValue(key, out var element) || element.ValueKind == JsonValueKind.Null)
            return defaultValue;

        if (element.ValueKind != JsonValueKind.String)
        {
            errors.Add($"{key} deve ser uma string.");
            return defaultValue;
        }

        return element.GetString() ?? string.Empty;
    }

    private static string? ReadOptionalString(
        Dictionary<string, JsonElement> props,
        string key,
        List<string> errors)
    {
        if (!props.TryGetValue(key, out var element) || element.ValueKind == JsonValueKind.Null)
            return null;

        if (element.ValueKind != JsonValueKind.String)
        {
            errors.Add($"{key} deve ser uma string ou null.");
            return null;
        }

        return element.GetString();
    }

    private static bool ReadOptionalBool(
        Dictionary<string, JsonElement> props,
        string key,
        bool defaultValue,
        List<string> errors)
    {
        if (!props.TryGetValue(key, out var element) || element.ValueKind == JsonValueKind.Null)
            return defaultValue;

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => AddBoolError(key, defaultValue, errors),
        };
    }

    private static bool AddBoolError(string key, bool defaultValue, List<string> errors)
    {
        errors.Add($"{key} deve ser um booleano.");
        return defaultValue;
    }

    private static string? SafeReadString(Dictionary<string, JsonElement> props, string key)
    {
        if (!props.TryGetValue(key, out var element) || element.ValueKind != JsonValueKind.String)
            return null;

        return element.GetString();
    }

    private static bool SafeReadBool(Dictionary<string, JsonElement> props, string key, bool defaultValue)
    {
        if (!props.TryGetValue(key, out var element))
            return defaultValue;

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue,
        };
    }
}
