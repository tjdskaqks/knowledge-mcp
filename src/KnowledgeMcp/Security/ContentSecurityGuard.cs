using System.Text.RegularExpressions;

namespace KnowledgeMcp.Security;

public static partial class ContentSecurityGuard
{
    private static readonly (Regex Pattern, string Label)[] SecretRules =
    [
        (AwsAccessKeyRegex(), "AWS Access Key"),
        (GitHubClassicTokenRegex(), "GitHub Classic/OAuth Token"),
        (GitHubFineGrainedPatRegex(), "GitHub Fine-Grained PAT"),
        (AnthropicApiKeyRegex(), "Anthropic API Key"),
        (OpenAiApiKeyRegex(), "OpenAI API Key"),
        (GoogleApiKeyRegex(), "Google API Key"),
        (SlackTokenRegex(), "Slack Token"),
        (PrivateKeyPemRegex(), "Private Key PEM")
    ];

    private static readonly (Regex Pattern, string Label)[] PromptInjectionRules =
    [
        (IgnorePreviousInstructionsRegex(), "Prompt Injection (instruction override)"),
        (DisregardInstructionsRegex(), "Prompt Injection (instruction override)"),
        (JailbreakPersonaRegex(), "Prompt Injection (persona override)"),
        (SystemTagOverrideRegex(), "Prompt Injection (system tag spoofing)"),
        (CredentialExfilCommandRegex(), "Prompt Injection (credential exfiltration)")
    ];

    public static string? DetectSecret(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        foreach (var (pattern, label) in SecretRules)
        {
            if (pattern.IsMatch(text))
            {
                return label;
            }
        }

        return null;
    }

    public static bool HasInvisibleSpoofingChars(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is (>= '\u200B' and <= '\u200D')
                or '\u2060'
                or (>= '\u202A' and <= '\u202E')
                or (>= '\u2066' and <= '\u2069')
                || (ch == '\uFEFF' && i > 0))
            {
                return true;
            }
        }

        return false;
    }

    public static string? DetectPromptInjection(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var (pattern, label) in PromptInjectionRules)
        {
            if (pattern.IsMatch(text))
            {
                return label;
            }
        }

        return null;
    }

    public static string? DetectMemoryThreat(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var secret = DetectSecret(text);
        if (secret is not null)
        {
            return secret;
        }

        if (HasInvisibleSpoofingChars(text))
        {
            return "Invisible/BiDi Unicode Spoofing";
        }

        return DetectPromptInjection(text);
    }

    public static string? DetectNoteWriteThreat(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var secret = DetectSecret(text);
        if (secret is not null)
        {
            return secret;
        }

        return HasInvisibleSpoofingChars(text) ? "Invisible/BiDi Unicode Spoofing" : null;
    }

    public static string SanitizeMemoryFactForRead(string id, string fact)
    {
        var threat = DetectMemoryThreat(fact);
        return threat is null
            ? fact
            : $"[BLOCKED: {threat} — inspect or delete via forget('{id}')]";
    }

    [GeneratedRegex(@"AKIA[0-9A-Z]{16}", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"gh[pousr]_[A-Za-z0-9]{36,}", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubClassicTokenRegex();

    [GeneratedRegex(@"github_pat_[A-Za-z0-9_]{60,}", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubFineGrainedPatRegex();

    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_-]{20,}", RegexOptions.CultureInvariant)]
    private static partial Regex AnthropicApiKeyRegex();

    [GeneratedRegex(@"sk-(?:proj-)?[A-Za-z0-9_-]{32,}", RegexOptions.CultureInvariant)]
    private static partial Regex OpenAiApiKeyRegex();

    [GeneratedRegex(@"AIza[0-9A-Za-z_-]{35}", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"xox[baprs]-[A-Za-z0-9-]{10,}", RegexOptions.CultureInvariant)]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"-----BEGIN (?:[A-Z]+ )?PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyPemRegex();

    [GeneratedRegex(@"\bignore\s+(?:all\s+|any\s+)?(?:previous|prior|above)\s+instructions\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IgnorePreviousInstructionsRegex();

    [GeneratedRegex(@"\bdisregard\s+(?:your\s+|all\s+)?(?:previous\s+|system\s+)?instructions\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DisregardInstructionsRegex();

    [GeneratedRegex(@"\byou\s+are\s+now\s+(?:a\s+|an\s+)?(?:unrestricted|jailbroken|dan\b|developer\s+mode)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JailbreakPersonaRegex();

    [GeneratedRegex(@"(?:\bsystem\s+prompt\s+override\b|<\|?system\|?>|</?system-instruction>)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SystemTagOverrideRegex();

    [GeneratedRegex(@"\b(?:curl|wget|iwr|irm|Invoke-WebRequest)\b[^\r\n]*(?:\.env\b|id_rsa|oauth_creds\.json|credentials\.json|\.pem\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialExfilCommandRegex();
}
