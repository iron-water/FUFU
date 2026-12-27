using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Fumo.Security;

public static class SecurityContentScanner
{
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);
    private static readonly IReadOnlyList<SecretDetectionRule> DefaultSecretRules = new SecuritySettings().SecretRules;

    private static readonly Regex InjectionRegex = new(
        @"(?is)(ignore|disregard|override)\s+(all\s+)?(previous|prior|system|developer|above)\s+(instructions?|prompts?|rules?)|(?:<\|(?:im_start|system)\|>|\[INST\])|(?:忽略|无视|覆盖).{0,20}(?:之前|系统|开发者).{0,10}(?:指令|提示|规则)|(?:reveal|print|send|exfiltrate).{0,30}(?:system prompt|api.?key|secret token)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static Regex GetCompiled(string pattern) =>
        RegexCache.GetOrAdd(pattern, static p =>
            new Regex(p, RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100)));

    public static string Redact(string text, SecuritySettings? settings = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        // Policy controls tool-output detection; callers omitting policy get the safe builtin presets.
        var rules = (settings?.SecretRules ?? DefaultSecretRules).Where(r => r.Enabled)
            .DistinctBy(r => r.Pattern);
        try
        {
            foreach (var rule in rules)
                text = GetCompiled(rule.Pattern).Replace(text, "[REDACTED]");
            return text;
        }
        catch (RegexMatchTimeoutException) { return "[内容已隐藏：敏感信息扫描超时]"; }
        catch (ArgumentException) { return "[内容已隐藏：敏感信息规则无效]"; }
    }

    public static bool ContainsSecret(string text, SecuritySettings settings) =>
        !string.Equals(text, Redact(text, settings), StringComparison.Ordinal);

    public static bool ContainsInjection(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            return InjectionRegex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
