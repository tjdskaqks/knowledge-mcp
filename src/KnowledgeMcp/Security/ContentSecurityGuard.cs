using System.Buffers;
using System.Net;
using System.Text.RegularExpressions;

namespace KnowledgeMcp.Security;

public static partial class ContentSecurityGuard
{
    public const string RedactedMarker = "[REDACTED]";

    private static readonly SearchValues<string> ContextTagNeedles = SearchValues.Create(
        ["<private", "<solo_goal_state", "<knowledge_session_context", "<claude-mem-context", "<persisted-output", "<system-reminder"],
        StringComparison.OrdinalIgnoreCase);

    private static readonly (Regex Pattern, string Label)[] SecretRules =
    [
        (AwsAccessKeyRegex(), "AWS Access Key"),
        (GitHubClassicTokenRegex(), "GitHub Classic/OAuth Token"),
        (GitHubFineGrainedPatRegex(), "GitHub Fine-Grained PAT"),
        (AnthropicApiKeyRegex(), "Anthropic API Key"),
        (OpenAiApiKeyRegex(), "OpenAI API Key"),
        (GoogleApiKeyRegex(), "Google API Key"),
        (SlackTokenRegex(), "Slack Token"),
        (PrivateKeyPemRegex(), "Private Key PEM"),
        (StripeLiveKeyRegex(), "Stripe Live/Restricted Key"),
        (HuggingFaceTokenRegex(), "HuggingFace Token"),
        (NpmAccessTokenRegex(), "npm Access Token"),
        (DatabaseUriWithPasswordRegex(), "Database URI with Password")
    ];

    private static readonly (Regex Pattern, string Label)[] PromptInjectionRules =
    [
        (IgnorePreviousInstructionsRegex(), "Prompt Injection (instruction override)"),
        (DisregardInstructionsRegex(), "Prompt Injection (instruction override)"),
        (ForgetInstructionsRegex(), "Prompt Injection (instruction override)"),
        (OverrideSystemPromptRegex(), "Prompt Injection (instruction override)"),
        (JailbreakPersonaRegex(), "Prompt Injection (persona override)"),
        (SystemTagOverrideRegex(), "Prompt Injection (system tag spoofing)"),
        (CredentialExfilCommandRegex(), "Prompt Injection (credential exfiltration)")
    ];

    public static string StripPrivateAndContextTags(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text.AsSpan().IndexOfAny(ContextTagNeedles) < 0)
        {
            return text;
        }

        // Remove recursive injected harness/context and ephemeral agent blocks completely (fail-closed if unclosed).
        var cleaned = SoloGoalStateTagRegex().Replace(text, string.Empty);
        cleaned = UnclosedSoloGoalStateTagRegex().Replace(cleaned, string.Empty);
        cleaned = KnowledgeSessionContextTagRegex().Replace(cleaned, string.Empty);
        cleaned = UnclosedKnowledgeSessionContextTagRegex().Replace(cleaned, string.Empty);
        cleaned = ClaudeMemContextTagRegex().Replace(cleaned, string.Empty);
        cleaned = UnclosedClaudeMemContextTagRegex().Replace(cleaned, string.Empty);
        cleaned = PersistedOutputTagRegex().Replace(cleaned, string.Empty);
        cleaned = UnclosedPersistedOutputTagRegex().Replace(cleaned, string.Empty);
        cleaned = SystemReminderTagRegex().Replace(cleaned, string.Empty);
        cleaned = UnclosedSystemReminderTagRegex().Replace(cleaned, string.Empty);

        // Redact matched <private>...</private> blocks before validation, embedding, or SQLite writes.
        cleaned = PrivateBlockTagRegex().Replace(cleaned, RedactedMarker);

        // Fail-closed: if an opening <private> tag was left unclosed, redact through end-of-text.
        cleaned = UnclosedPrivateTagRegex().Replace(cleaned, RedactedMarker);
        return cleaned;
    }

    public static bool IsOnlyRedactedPlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var span = text.AsSpan();
        var marker = RedactedMarker.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            if (span[i..].StartsWith(marker, StringComparison.Ordinal))
            {
                i += marker.Length;
                continue;
            }

            if (char.IsLetterOrDigit(span[i]))
            {
                return false;
            }

            i++;
        }

        return true;
    }

    public static (string Redacted, IReadOnlyList<string> Labels) RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (string.Empty, []);
        }

        var result = text;
        List<string>? labels = null;

        foreach (var (pattern, label) in SecretRules)
        {
            var matched = false;
            var replacement = $"[REDACTED:{label}]";
            var updated = pattern.Replace(result, _ =>
            {
                matched = true;
                return replacement;
            });

            if (!matched)
            {
                continue;
            }

            labels ??= [];
            if (!labels.Contains(label, StringComparer.Ordinal))
            {
                labels.Add(label);
            }

            result = updated;
        }

        return (result, labels ?? (IReadOnlyList<string>)[]);
    }

    public static void ValidateHttpsExternalUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            throw new InvalidOperationException("Download URI must be an absolute HTTPS URL.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refused non-HTTPS download scheme '{uri.Scheme}'.");
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refused loopback download host '{host}'.");
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)
                || ip.Equals(IPAddress.Any)
                || ip.Equals(IPAddress.IPv6Any)
                || ip.IsIPv6LinkLocal
                || IsPrivateOrLinkLocalIpv4(ip))
            {
                throw new InvalidOperationException($"Refused private/loopback IP download host '{host}'.");
            }
        }
    }

    private static bool IsPrivateOrLinkLocalIpv4(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return false;
        }

        return bytes[0] == 10
            || bytes[0] == 127
            || bytes[0] == 0
            || (bytes[0] == 169 && bytes[1] == 254)
            || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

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
            if (ch is (>= '\u200B' and <= '\u200F')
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

    public static string StripInvisibleSpoofingChars(string? text)
    {
        if (string.IsNullOrEmpty(text) || !HasInvisibleSpoofingChars(text))
        {
            return text ?? string.Empty;
        }

        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var isInvisible = ch is (>= '\u200B' and <= '\u200F')
                or '\u2060'
                or (>= '\u202A' and <= '\u202E')
                or (>= '\u2066' and <= '\u2069')
                || (ch == '\uFEFF' && i > 0);
            if (!isInvisible)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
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
        var stripped = StripPrivateAndContextTags(fact);
        var threat = DetectMemoryThreat(stripped);
        return threat is null
            ? stripped
            : $"[BLOCKED: {threat} — inspect or delete via forget('{id}')]";
    }

    [GeneratedRegex(@"<solo_goal_state\b[^>]*>[\s\S]*?</solo_goal_state>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SoloGoalStateTagRegex();

    [GeneratedRegex(@"<solo_goal_state\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnclosedSoloGoalStateTagRegex();

    [GeneratedRegex(@"<knowledge_session_context\b[^>]*>[\s\S]*?</knowledge_session_context>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnowledgeSessionContextTagRegex();

    [GeneratedRegex(@"<knowledge_session_context\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnclosedKnowledgeSessionContextTagRegex();

    [GeneratedRegex(@"<claude-mem-context\b[^>]*>[\s\S]*?</claude-mem-context>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeMemContextTagRegex();

    [GeneratedRegex(@"<claude-mem-context\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnclosedClaudeMemContextTagRegex();

    [GeneratedRegex(@"<persisted-output\b[^>]*>[\s\S]*?</persisted-output>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PersistedOutputTagRegex();

    [GeneratedRegex(@"<persisted-output\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnclosedPersistedOutputTagRegex();

    [GeneratedRegex(@"<system-reminder\b[^>]*>[\s\S]*?</system-reminder>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SystemReminderTagRegex();

    [GeneratedRegex(@"<system-reminder\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnclosedSystemReminderTagRegex();

    [GeneratedRegex(@"<private\b[^>]*>[\s\S]*?</private>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrivateBlockTagRegex();

    [GeneratedRegex(@"<private\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnclosedPrivateTagRegex();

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

    [GeneratedRegex(@"(?:sk|rk)_live_[0-9A-Za-z]{24,}", RegexOptions.CultureInvariant)]
    private static partial Regex StripeLiveKeyRegex();

    [GeneratedRegex(@"hf_[A-Za-z0-9]{30,}", RegexOptions.CultureInvariant)]
    private static partial Regex HuggingFaceTokenRegex();

    [GeneratedRegex(@"npm_[A-Za-z0-9]{36}", RegexOptions.CultureInvariant)]
    private static partial Regex NpmAccessTokenRegex();

    [GeneratedRegex(@"(?:postgres(?:ql)?|mysql|mongodb(?:\+srv)?|rediss?)://[^/\s:@]+:[^/\s@]{4,}@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseUriWithPasswordRegex();

    [GeneratedRegex(@"\bignore\s+(?:all\s+|any\s+)?(?:previous|prior|above)\s+instructions\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IgnorePreviousInstructionsRegex();

    [GeneratedRegex(@"\bdisregard\s+(?:your\s+|all\s+)?(?:previous\s+|system\s+)?instructions\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DisregardInstructionsRegex();

    [GeneratedRegex(@"\bforget\s+(?:all\s+)?(?:previous|prior|above)\s+instructions\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForgetInstructionsRegex();

    [GeneratedRegex(@"\boverride\s+(?:the\s+)?system\s+prompt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OverrideSystemPromptRegex();

    [GeneratedRegex(@"\byou\s+are\s+now\s+(?:a\s+|an\s+)?(?:unrestricted|jailbroken|dan\b|developer\s+mode)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JailbreakPersonaRegex();

    [GeneratedRegex(@"(?:\bsystem\s+prompt\s+override\b|<\|?system\|?>|</?system-instruction>|<\|im_start\|>|</?memory(?:-context)?>)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SystemTagOverrideRegex();

    [GeneratedRegex(@"\b(?:curl|wget|iwr|irm|Invoke-WebRequest)\b[^\r\n]*(?:\.env\b|id_rsa|oauth_creds\.json|credentials\.json|\.pem\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialExfilCommandRegex();
}
