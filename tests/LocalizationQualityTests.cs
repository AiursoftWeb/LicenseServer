using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public partial class LocalizationQualityTests
{
    private static string SourceRoot =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "src", "Aiursoft.LicenseServer"));

    private static string ResourcesRoot =>
        Path.Combine(SourceRoot, "Resources");

    private static string ViewsRoot =>
        Path.Combine(SourceRoot, "Views");

    private static readonly string[] Expected28Locales =
    [
        "ar-SA", "da-DK", "de-DE", "el-GR", "en-GB", "es-ES", "fi-FI",
        "fr-FR", "hi-IN", "hr-HR", "id-ID", "it-IT", "ja-JP", "ko-KR",
        "nl-NL", "pl-PL", "pt-BR", "pt-PT", "ro-RO", "ru-RU", "sv-SE",
        "th-TH", "tr-TR", "uk-UA", "vi-VN", "zh-CN", "zh-HK", "zh-TW"
    ];

    private static readonly HashSet<string> CjkLocales =
    [
        "zh-CN", "zh-TW", "zh-HK", "ja-JP", "ko-KR"
    ];

    private static readonly HashSet<string> CyrillicLocales =
    [
        "ru-RU", "uk-UA"
    ];

    private static IEnumerable<(string RelativePath, string Locale, string Key, string Value)> EnumerateAllEntries()
    {
        var files = Directory.GetFiles(ResourcesRoot, "*.resx", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(ResourcesRoot, file).Replace('\\', '/');
            var m = LocaleSuffixRegex().Match(rel);
            if (!m.Success)
            {
                continue;
            }

            var locale = m.Groups[1].Value;
            var doc = XDocument.Load(file);
            foreach (var data in doc.Root!.Elements("data"))
            {
                var key = data.Attribute("name")?.Value ?? string.Empty;
                var val = data.Element("value")?.Value ?? string.Empty;
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                yield return (rel, locale, key, val);
            }
        }
    }

    [TestMethod]
    public void AllResxFilesParseCleanlyAndHaveNoEmptyValues()
    {
        var empty = new List<string>();
        var total = 0;
        foreach (var (rel, _, key, val) in EnumerateAllEntries())
        {
            total++;
            if (string.IsNullOrWhiteSpace(val))
            {
                empty.Add($"{rel} :: {key}");
            }
        }

        Assert.IsGreaterThan(10000, total, "Expected full LicenseServer .resx catalog.");
        Assert.AreEqual(0, empty.Count, "Empty .resx values found:\n" + string.Join("\n", empty.Take(20)));
    }

    [TestMethod]
    public void NoCrossScriptOrIntraWordMixedScriptLeaks()
    {
        var violations = new List<string>();
        foreach (var (rel, locale, key, val) in EnumerateAllEntries())
        {
            if (!CjkLocales.Contains(locale) && CjkRegex().IsMatch(val) && !CjkRegex().IsMatch(key))
            {
                violations.Add($"[CJK in {locale}] {rel}: {val}");
            }

            if (!CyrillicLocales.Contains(locale) && CyrillicRegex().IsMatch(val) && !CyrillicRegex().IsMatch(key))
            {
                violations.Add($"[Cyrillic in {locale}] {rel}: {val}");
            }

            if (locale != "ar-SA" && ArabicRegex().IsMatch(val) && !ArabicRegex().IsMatch(key))
            {
                violations.Add($"[Arabic in {locale}] {rel}: {val}");
            }

            if (locale != "el-GR" && GreekRegex().IsMatch(val) && !GreekRegex().IsMatch(key))
            {
                violations.Add($"[Greek in {locale}] {rel}: {val}");
            }

            if (locale != "th-TH" && ThaiRegex().IsMatch(val) && !ThaiRegex().IsMatch(key))
            {
                violations.Add($"[Thai in {locale}] {rel}: {val}");
            }

            if (locale != "hi-IN" && DevanagariRegex().IsMatch(val) && !DevanagariRegex().IsMatch(key))
            {
                violations.Add($"[Devanagari in {locale}] {rel}: {val}");
            }

            if (locale != "vi-VN" && VietnameseOnlyDiacriticRegex().IsMatch(val) && !VietnameseOnlyDiacriticRegex().IsMatch(key))
            {
                violations.Add($"[Vietnamese diacritic in {locale}] {rel}: {val}");
            }

            if (locale == "ko-KR" && HanCharacterRegex().IsMatch(val))
            {
                violations.Add($"[Han char in ko-KR] {rel}: {val}");
            }

            // Intra-word mixed-script guard (prevents LLM monsters like "Γenuινότητας", "görüntώσετε", "αватаρ", "Ersatzz码").
            foreach (Match tok in LetterTokenRegex().Matches(val))
            {
                var w = tok.Value;
                var hasLatin = LatinLetterRegex().IsMatch(w);
                var hasGreek = GreekRegex().IsMatch(w);
                var hasCyrillic = CyrillicRegex().IsMatch(w);
                if ((hasGreek && hasLatin) || (hasCyrillic && hasLatin) || (hasGreek && hasCyrillic))
                {
                    violations.Add($"[Mixed-script token '{w}'] {rel}: {val}");
                }
            }
        }

        Assert.AreEqual(0, violations.Count, "Cross-script / mixed-script leaks found:\n" + string.Join("\n", violations.Take(25)));
    }

    [TestMethod]
    public void HongKongTraditionalChineseUsesFormalWrittenStyle()
    {
        var violations = new List<string>();
        foreach (var (rel, locale, _, val) in EnumerateAllEntries())
        {
            if (locale != "zh-HK")
            {
                continue;
            }

            if (ColloquialCantoneseRegex().IsMatch(val))
            {
                violations.Add($"{rel}: {val}");
            }
        }

        Assert.AreEqual(0, violations.Count, "Colloquial Cantonese found in zh-HK:\n" + string.Join("\n", violations.Take(25)));
    }

    [TestMethod]
    public void FormatPlaceholdersAndTemplateTokensArePreserved()
    {
        var violations = new List<string>();
        foreach (var (rel, _, key, val) in EnumerateAllEntries())
        {
            var keyPh = FormatPlaceholderRegex().Matches(key).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var valPh = FormatPlaceholderRegex().Matches(val).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (!keyPh.SequenceEqual(valPh))
            {
                violations.Add($"[Placeholder] {rel} :: key=[{string.Join(",", keyPh)}] vs val=[{string.Join(",", valPh)}] ({key})");
            }

            foreach (var token in new[] { "__TX__", "__EMAIL__" })
            {
                if (key.Contains(token, StringComparison.Ordinal) && !val.Contains(token, StringComparison.Ordinal))
                {
                    violations.Add($"[Missing {token}] {rel} :: {key}");
                }
            }
        }

        Assert.AreEqual(0, violations.Count, "Placeholder mismatches found:\n" + string.Join("\n", violations.Take(25)));
    }

    [TestMethod]
    public void NoRepetitionLoopsOrRunawayLengthInflation()
    {
        var violations = new List<string>();
        foreach (var (rel, locale, key, val) in EnumerateAllEntries())
        {
            if (WordRepeatRegex().IsMatch(val) && !WordRepeatRegex().IsMatch(key))
            {
                violations.Add($"[Word repeat] {rel}: {val[..Math.Min(120, val.Length)]}");
            }

            var sub = SubstringRepeatRegex().Match(val);
            if (sub.Success && !SubstringRepeatRegex().IsMatch(key) &&
                !string.IsNullOrWhiteSpace(sub.Groups[1].Value) &&
                !PunctOnlyRegex().IsMatch(sub.Groups[1].Value))
            {
                violations.Add($"[Substring repeat] {rel}: {sub.Value}");
            }

            if (key.Length >= 25)
            {
                var ratio = (double)val.Length / key.Length;
                var maxRatio = locale is "el-GR" or "ru-RU" or "uk-UA" or "de-DE" or "fi-FI" or "hi-IN" or "ar-SA" ? 3.5 : 3.2;
                if (ratio > maxRatio && val.Length > 110)
                {
                    violations.Add($"[Inflation {ratio:F2}x] {rel}: {key[..Math.Min(60, key.Length)]}");
                }
            }
        }

        Assert.AreEqual(0, violations.Count, "Repetition / runaway length issues found:\n" + string.Join("\n", violations.Take(20)));
    }

    [TestMethod]
    public void NoMarkdownSyntaxOrDoubleEscapedEntitiesLeakIntoResx()
    {
        var violations = new List<string>();
        foreach (var (rel, _, key, val) in EnumerateAllEntries())
        {
            if (val.Contains("```", StringComparison.Ordinal) && !key.Contains("```", StringComparison.Ordinal))
            {
                violations.Add($"[Code fence] {rel}: {val}");
            }

            if (MarkdownBoldRegex().IsMatch(val) && !MarkdownBoldRegex().IsMatch(key))
            {
                violations.Add($"[Markdown bold] {rel}: {val}");
            }

            if (DoubleEscapedEntityRegex().IsMatch(val) && !DoubleEscapedEntityRegex().IsMatch(key))
            {
                violations.Add($"[Double-escaped entity] {rel}: {val}");
            }
        }

        Assert.AreEqual(0, violations.Count, "Formatting leaks found:\n" + string.Join("\n", violations.Take(20)));
    }

    [TestMethod]
    public void CriticalLegalBrandsAndRegressionBlocklistAreClean()
    {
        var violations = new List<string>();
        string[] requiredTokens = ["AIURSOFT LIMITED", "GPLv3", "Paddle", "paddle.net"];
        string[] forbiddenSubstrings =
        [
            "Pulă",
            "pulă",
            "σήματα υδραυλικού",
            "Licencié à",
            "Piscina de licen",
            "Piscina de Licen",
            "Licenčni bazen",
            "Licytowanie",
            "Γenuινότητας",
            "Γenuinity",
            "görüntώσετε",
            "görüntιέτε",
            "Ersatzz码",
            "ใบสั่ง",
            "Ιστορικό Εισερχομένων",
            "licenziati",
            "Redeamează",
            "verokuitut",
            "povraćaji",
            "porezna ispostava",
            "Aktivoitut",
            "ladaa ylös",
            "Betroffen enhet",
            "Vakiotapahtuma",
            "Kirjautuu automaattisesti",
            "Зацікавлений пристрій",
            "Стандартні залишки",
            "Valjdo do",
            "Hitro zahtjev",
            "escalatate",
            "escalamate",
            "Problembeschrijving",
            "Betroffen apparaat",
            "Αδειές",
            "Lipputiedot",
            "bileturile",
            "Redeemați",
            "Svarslösa ärenden",
            "Tukee kaappauksia",
            "Voimassa asti"
        ];

        foreach (var (rel, locale, key, val) in EnumerateAllEntries())
        {
            foreach (var token in requiredTokens)
            {
                if (key.Contains(token, StringComparison.Ordinal) && !val.Contains(token, StringComparison.Ordinal))
                {
                    violations.Add($"[Dropped '{token}'] {rel}: {val}");
                }
            }

            foreach (var bad in forbiddenSubstrings)
            {
                if (val.Contains(bad, StringComparison.Ordinal))
                {
                    violations.Add($"[Forbidden '{bad}'] {rel}: {val}");
                }
            }

            if (locale == "ja-JP" && val.Contains('兑'))
            {
                violations.Add($"[Simplified '兑' in ja-JP] {rel}: {val}");
            }

            if (locale == "pt-PT" && val.Contains("bilhete", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"[Cinema/transport 'bilhete' in pt-PT] {rel}: {val}");
            }

            if (locale == "ro-RO" && val.Contains("bilet", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"[Transport 'bilet' in ro-RO] {rel}: {val}");
            }
        }

        Assert.AreEqual(0, violations.Count, "Brand / regression blocklist violations:\n" + string.Join("\n", violations.Take(25)));
    }

    [TestMethod]
    public void BritishEnglishResourcesHaveNoForeignLanguageLeaks()
    {
        var violations = new List<string>();
        foreach (var (rel, locale, key, val) in EnumerateAllEntries())
        {
            if (locale != "en-GB" || string.Equals(key, val, StringComparison.Ordinal))
            {
                continue;
            }

            var keyWords = AsciiWordRegex().Matches(key.ToLowerInvariant()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            var valWords = AsciiWordRegex().Matches(val.ToLowerInvariant()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            if (keyWords.Count >= 6 && valWords.Count >= 6)
            {
                var intersection = keyWords.Count(w => valWords.Contains(w));
                var union = keyWords.Count + valWords.Count - intersection;
                var jaccard = union > 0 ? (double)intersection / union : 1.0;
                if (jaccard < 0.25)
                {
                    violations.Add($"[en-GB foreign leak Jaccard {jaccard:F2}] {rel}: '{key}' => '{val}'");
                }
            }
        }

        Assert.AreEqual(0, violations.Count, "en-GB foreign-language leaks found:\n" + string.Join("\n", violations.Take(20)));
    }

    [TestMethod]
    public void NoCaseOnlyKeyMismatchesBetweenViewsAndResx()
    {
        var violations = new List<string>();
        var views = Directory.GetFiles(ViewsRoot, "*.cshtml", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal);

        foreach (var view in views)
        {
            var relView = Path.GetRelativePath(ViewsRoot, view).Replace('\\', '/');
            var content = File.ReadAllText(view);
            var keys = ViewLocalizerKeyRegex().Matches(content)
                .Select(m => m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\'", "'").Replace("\\n", "\n").Replace("\\\\", "\\"))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            var resxBase = Path.Combine(ResourcesRoot, "Views", relView[..^".cshtml".Length]);
            var sampleResx = $"{resxBase}.zh-CN.resx";
            if (!File.Exists(sampleResx))
            {
                continue;
            }

            var doc = XDocument.Load(sampleResx);
            var exactKeys = new HashSet<string>(
                doc.Root!.Elements("data").Select(e => e.Attribute("name")?.Value ?? string.Empty),
                StringComparer.Ordinal);
            var lowerMap = exactKeys
                .GroupBy(k => k.ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var k in keys)
            {
                if (!exactKeys.Contains(k) && lowerMap.TryGetValue(k.ToLowerInvariant(), out var actual))
                {
                    violations.Add($"Views/{relView} :: code='{k}' vs resx='{actual}'");
                }
            }
        }

        Assert.AreEqual(0, violations.Count, "Case-only Localizer key mismatches found:\n" + string.Join("\n", violations));
    }

    private static string UnescapeCSharpString(string raw) =>
        raw.Replace("\\\"", "\"")
            .Replace("\\'", "'")
            .Replace("\\n", "\n")
            .Replace("\\\\", "\\");

    private static Dictionary<string, string> LoadResxMap(string resxPath)
    {
        var doc = XDocument.Load(resxPath);
        return doc.Root!.Elements("data")
            .Where(e => !string.IsNullOrWhiteSpace(e.Attribute("name")?.Value))
            .GroupBy(e => e.Attribute("name")!.Value, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.First().Element("value")?.Value ?? string.Empty,
                StringComparer.Ordinal);
    }

    private static void AssertKeysExistInAll28Locales(
        Dictionary<string, HashSet<string>> keysByResourceBase,
        string scopeDescription)
    {
        var missing = new List<string>();
        foreach (var (resBaseRel, keys) in keysByResourceBase.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (keys.Count == 0)
            {
                continue;
            }

            foreach (var locale in Expected28Locales)
            {
                var resxPath = Path.Combine(ResourcesRoot, $"{resBaseRel}.{locale}.resx");
                if (!File.Exists(resxPath))
                {
                    missing.Add($"[Missing file] {resBaseRel}.{locale}.resx (needed by {keys.Count} keys)");
                    continue;
                }

                var map = LoadResxMap(resxPath);
                var lowerMap = map.Keys
                    .GroupBy(k => k.ToLowerInvariant(), StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                foreach (var key in keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!map.TryGetValue(key, out var val) || string.IsNullOrWhiteSpace(val))
                    {
                        var hint = lowerMap.TryGetValue(key.ToLowerInvariant(), out var actual)
                            ? $" (case mismatch: resx has '{actual}')"
                            : string.Empty;
                        missing.Add($"[{resBaseRel}.{locale}.resx] missing key: {key}{hint}");
                    }
                }
            }
        }

        Assert.AreEqual(
            0,
            missing.Count,
            $"Missing {scopeDescription} across 28 locales ({missing.Count} total):\n" +
            string.Join("\n", missing.Take(40)));
    }

    [TestMethod]
    public void AllLocalizerKeysUsedInSourceExistInAll28Locales()
    {
        // Map C# class names in Controllers/Services/Configuration/Authorization to their .resx base path
        // so typed injections like IStringLocalizer<AppPermissions> or IStringLocalizer<SettingsMap> resolve accurately.
        var typeToResourceBase = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] csDirectories = ["Controllers", "Services", "Configuration", "Authorization"];
        var csFiles = new List<string>();
        foreach (var dir in csDirectories)
        {
            var fullDir = Path.Combine(SourceRoot, dir);
            if (!Directory.Exists(fullDir))
            {
                continue;
            }

            foreach (var cs in Directory.GetFiles(fullDir, "*.cs", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                csFiles.Add(cs);
                var relBase = Path.GetRelativePath(SourceRoot, cs).Replace('\\', '/')[..^".cs".Length];
                var className = Path.GetFileNameWithoutExtension(cs);
                typeToResourceBase.TryAdd(className, relBase);
            }
        }

        var allSourceFiles = new List<(string Path, string DefaultResourceBase)>();
        foreach (var view in Directory.GetFiles(ViewsRoot, "*.cshtml", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(SourceRoot, view).Replace('\\', '/');
            if (rel.EndsWith("_ViewImports.cshtml", StringComparison.Ordinal) ||
                rel.EndsWith("_ViewStart.cshtml", StringComparison.Ordinal))
            {
                continue;
            }

            allSourceFiles.Add((view, rel[..^".cshtml".Length]));
        }

        foreach (var viewCs in Directory.GetFiles(ViewsRoot, "*.cs", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(SourceRoot, viewCs).Replace('\\', '/');
            allSourceFiles.Add((viewCs, rel[..^".cs".Length]));
        }

        foreach (var cs in csFiles)
        {
            var rel = Path.GetRelativePath(SourceRoot, cs).Replace('\\', '/');
            allSourceFiles.Add((cs, rel[..^".cs".Length]));
        }

        var keysByResourceBase = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (sourcePath, defaultResBase) in allSourceFiles)
        {
            var content = File.ReadAllText(sourcePath);

            // Resolve typed IStringLocalizer<TargetType> varName declarations in this file.
            var varToResourceBase = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match inj in TypedLocalizerDeclRegex().Matches(content))
            {
                var targetType = inj.Groups[1].Value;
                var varName = inj.Groups[2].Value;
                if (typeToResourceBase.TryGetValue(targetType, out var resolvedBase))
                {
                    varToResourceBase[varName] = resolvedBase;
                }
            }

            foreach (Match call in AnyLocalizerKeyRegex().Matches(content))
            {
                var varName = call.Groups[1].Value;
                var key = UnescapeCSharpString(call.Groups[2].Value);
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                var targetBase = varToResourceBase.GetValueOrDefault(varName, defaultResBase);
                if (!keysByResourceBase.TryGetValue(targetBase, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    keysByResourceBase[targetBase] = set;
                }

                set.Add(key);
            }
        }

        Assert.IsGreaterThanOrEqualTo(
            40,
            keysByResourceBase.Count,
            "Expected auto-discovery to cover Views, Controllers, Services, Configuration, and Authorization.");
        AssertKeysExistInAll28Locales(keysByResourceBase, "Localizer[...] keys");
    }

    [TestMethod]
    public void AllModelDataAnnotationsKeysExistInAll28Locales()
    {
        var modelsRoot = Path.Combine(SourceRoot, "Models");
        var keysByResourceBase = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var modelCs in Directory.GetFiles(modelsRoot, "*.cs", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var content = File.ReadAllText(modelCs);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in ModelDataAnnotationKeyRegex().Matches(content))
            {
                var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                var key = UnescapeCSharpString(raw);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    keys.Add(key);
                }
            }

            if (keys.Count > 0)
            {
                var relBase = Path.GetRelativePath(SourceRoot, modelCs).Replace('\\', '/')[..^".cs".Length];
                keysByResourceBase[relBase] = keys;
            }
        }

        Assert.IsGreaterThanOrEqualTo(25, keysByResourceBase.Count, "Expected full Models DataAnnotations coverage.");
        AssertKeysExistInAll28Locales(keysByResourceBase, "Model DataAnnotations ([Display]/[ErrorMessage]) keys");
    }

    [TestMethod]
    public void AllDynamicPageTitlesAndNavBarLabelsExistInAll28Locales()
    {
        var dynamicKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cs in Directory.GetFiles(SourceRoot, "*.cs", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(SourceRoot, cs).Replace('\\', '/');
            if (rel.StartsWith("obj/", StringComparison.Ordinal) ||
                rel.StartsWith("bin/", StringComparison.Ordinal))
            {
                continue;
            }

            var content = File.ReadAllText(cs);
            foreach (Match m in DynamicTitleOrNavRegex().Matches(content))
            {
                var key = UnescapeCSharpString(m.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    dynamicKeys.Add(key);
                }
            }
        }

        Assert.IsGreaterThanOrEqualTo(30, dynamicKeys.Count, "Expected dynamic PageTitle and RenderInNavBar keys.");
        var keysByResourceBase = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["Services/ViewModelArgsInjector"] = dynamicKeys
        };
        AssertKeysExistInAll28Locales(keysByResourceBase, "dynamic PageTitle / RenderInNavBar keys");
    }

    [TestMethod]
    public void EveryResourceGroupHasExact28LocalesAndNoDuplicateKeys()
    {
        var expectedSet = Expected28Locales.ToHashSet(StringComparer.Ordinal);
        var groups = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var violations = new List<string>();

        foreach (var file in Directory.GetFiles(ResourcesRoot, "*.resx", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(ResourcesRoot, file).Replace('\\', '/');
            var m = LocaleSuffixRegex().Match(rel);
            if (!m.Success)
            {
                violations.Add($"[Invalid locale filename] {rel}");
                continue;
            }

            var locale = m.Groups[1].Value;
            if (!expectedSet.Contains(locale))
            {
                violations.Add($"[Unexpected locale '{locale}'] {rel}");
                continue;
            }

            var baseRel = rel[..m.Index];
            if (!groups.TryGetValue(baseRel, out var locs))
            {
                locs = new HashSet<string>(StringComparer.Ordinal);
                groups[baseRel] = locs;
            }

            locs.Add(locale);

            var doc = XDocument.Load(file);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var data in doc.Root!.Elements("data"))
            {
                var key = data.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(key) && !seen.Add(key))
                {
                    violations.Add($"[Duplicate key (case-insensitive MSB3568)] {rel} :: {key}");
                }
            }
        }

        foreach (var (baseRel, locs) in groups.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var missingLocs = Expected28Locales.Where(l => !locs.Contains(l)).ToList();
            if (missingLocs.Count > 0)
            {
                violations.Add($"[Incomplete group {locs.Count}/28] {baseRel} missing: {string.Join(", ", missingLocs)}");
            }
        }

        Assert.IsGreaterThanOrEqualTo(80, groups.Count, "Expected full 80+ resource groups.");
        Assert.AreEqual(
            0,
            violations.Count,
            $"Resource group completeness / duplicate-key violations ({violations.Count} total):\n" +
            string.Join("\n", violations.Take(30)));
    }

    [TestMethod]
    public void NoOrphanResxFilesWithoutMatchingSourceFile()
    {
        var orphans = new List<string>();
        foreach (var file in Directory.GetFiles(ResourcesRoot, "*.resx", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(ResourcesRoot, file).Replace('\\', '/');
            var m = LocaleSuffixRegex().Match(rel);
            if (!m.Success)
            {
                continue;
            }

            var baseRel = rel[..m.Index];
            if (baseRel.StartsWith("Views/", StringComparison.Ordinal))
            {
                var viewPath = Path.Combine(SourceRoot, $"{baseRel}.cshtml");
                if (!File.Exists(viewPath))
                {
                    orphans.Add(rel);
                }
            }
            else if (baseRel.StartsWith("Controllers/", StringComparison.Ordinal) ||
                     baseRel.StartsWith("Services/", StringComparison.Ordinal) ||
                     baseRel.StartsWith("Models/", StringComparison.Ordinal) ||
                     baseRel.StartsWith("Configuration/", StringComparison.Ordinal) ||
                     baseRel.StartsWith("Authorization/", StringComparison.Ordinal))
            {
                var csPath = Path.Combine(SourceRoot, $"{baseRel}.cs");
                if (!File.Exists(csPath))
                {
                    orphans.Add(rel);
                }
            }
            else
            {
                orphans.Add(rel);
            }
        }

        Assert.AreEqual(
            0,
            orphans.Count,
            "Orphan .resx files with no matching source file:\n" + string.Join("\n", orphans.Take(30)));
    }

    [TestMethod]
    public void SiteBrandNameIsConsistentAcrossAll28Locales()
    {
        const string brandKey = "AnduinOS License Center";
        string[] brandResourceBases =
        [
            "Views/Home/Index",
            "Views/Buy/Index",
            "Views/Dashboard/Index",
            "Views/Shared/Components/MarketingFooter/Default",
            "Services/ViewModelArgsInjector",
            "Services/Commerce/OrderEmailService"
        ];

        var mismatches = new List<string>();
        foreach (var locale in Expected28Locales)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var baseRel in brandResourceBases)
            {
                var path = Path.Combine(ResourcesRoot, $"{baseRel}.{locale}.resx");
                var doc = XDocument.Load(path);
                var val = doc.Root!.Elements("data")
                    .FirstOrDefault(e => e.Attribute("name")?.Value == brandKey)
                    ?.Element("value")?.Value ?? "<MISSING>";
                values[baseRel] = val;
            }

            if (values.Values.Distinct(StringComparer.Ordinal).Count() > 1)
            {
                var summary = string.Join(", ", values.Select(kv => $"{kv.Key}='{kv.Value}'"));
                mismatches.Add($"[{locale}] {summary}");
            }
        }

        Assert.AreEqual(
            0,
            mismatches.Count,
            "Inconsistent localized 'AnduinOS License Center' brand name across views/services:\n" +
            string.Join("\n", mismatches));
    }

    [TestMethod]
    public void ViewsDoNotShadowViewImportsLocalizer()
    {
        var violations = new List<string>();
        foreach (var file in Directory.GetFiles(ViewsRoot, "*.cshtml", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            if (Path.GetFileName(file).Equals("_ViewImports.cshtml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ShadowedViewLocalizerRegex().IsMatch(File.ReadAllText(file)))
            {
                violations.Add(Path.GetRelativePath(ViewsRoot, file).Replace('\\', '/'));
            }
        }

        Assert.AreEqual(
            0,
            violations.Count,
            "Views shadowing @inject IViewLocalizer Localizer:\n" + string.Join("\n", violations));
    }

    [TestMethod]
    public void SupportTicketUploadCopyDoesNotClaimAtRestEncryption()
    {
        const string oldKey = "Encrypted private upload (up to 25 MB). Supports screenshots, log files, PDFs, and ZIP/TAR archives.";
        const string newKey = "Private upload over HTTPS with time-limited access links (up to 25 MB). Supports screenshots, log files, PDFs, and ZIP/TAR archives.";
        string[] forbiddenEncryptionClaims =
        [
            "encrypted",
            "加密",
            "chiffré",
            "verschlüsselt",
            "зашифрован",
            "暗号化",
            "암호화",
            "cifrada",
            "crittografato",
            "criptografado",
            "encriptado",
            "criptată",
            "krypteret",
            "krypterad",
            "salattu",
            "šifrirano",
            "szyfrowane",
            "terenkripsi",
            "şifreli",
            "шифроване",
            "mã hóa",
            "เข้ารหัส",
            "एन्क्रिप्टेड",
            "مشفّر",
            "κρυπτογραφημένο",
            "versleuteld"
        ];

        var viewPath = Path.Combine(ViewsRoot, "MySupport", "Create.cshtml");
        var viewContent = File.ReadAllText(viewPath);
        Assert.DoesNotContain(oldKey, viewContent, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(newKey, viewContent, StringComparison.Ordinal);

        var violations = new List<string>();
        foreach (var locale in Expected28Locales)
        {
            var resxPath = Path.Combine(ResourcesRoot, "Views", "MySupport", $"Create.{locale}.resx");
            var map = LoadResxMap(resxPath);
            if (map.ContainsKey(oldKey))
            {
                violations.Add($"[{locale}] still contains obsolete key '{oldKey}'");
            }

            if (!map.TryGetValue(newKey, out var value) || string.IsNullOrWhiteSpace(value))
            {
                violations.Add($"[{locale}] missing new upload helper key");
                continue;
            }

            if (!value.Contains("HTTPS", StringComparison.Ordinal))
            {
                violations.Add($"[{locale}] expected 'HTTPS' in upload helper copy: {value}");
            }

            foreach (var bad in forbiddenEncryptionClaims)
            {
                if (value.Contains(bad, StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"[{locale}] still contains encryption claim '{bad}': {value}");
                }
            }
        }

        Assert.AreEqual(
            0,
            violations.Count,
            "MySupport/Create upload helper copy violations:\n" + string.Join("\n", violations));
    }

    [TestMethod]
    public void RefundFeedbackCopyDoesNotMakeExaggeratedAnonymityPromises()
    {
        string[] targetSourceFiles =
        [
            Path.Combine(ViewsRoot, "RefundFeedback", "Index.cshtml"),
            Path.Combine(ViewsRoot, "CommerceAdmin", "RefundFeedback.cshtml"),
            Path.Combine(SourceRoot, "Controllers", "RefundFeedbackController.cs"),
            Path.Combine(SourceRoot, "Services", "Commerce", "RefundFeedbackEmailService.cs"),
            Path.Combine(SourceRoot, "Authorization", "AppPermissions.cs"),
            Path.Combine(SourceRoot, "Models", "RefundFeedbackViewModels", "IndexViewModel.cs")
        ];

        string[] forbiddenSourcePhrases =
        [
            "100% Anonymous",
            "100% anonymous",
            "completely anonymous",
            "Physically anonymous",
            "physically anonymous",
            "never linked to your order",
            "Your anonymous response",
            "Anonymous Refund Feedback"
        ];

        var violations = new List<string>();
        foreach (var file in targetSourceFiles)
        {
            var text = File.ReadAllText(file);
            foreach (var bad in forbiddenSourcePhrases)
            {
                if (text.Contains(bad, StringComparison.Ordinal))
                {
                    violations.Add($"[Source {Path.GetRelativePath(SourceRoot, file)}] still contains '{bad}'");
                }
            }
        }

        string[] resourceBases =
        [
            "Views/RefundFeedback/Index",
            "Views/CommerceAdmin/RefundFeedback",
            "Controllers/RefundFeedbackController",
            "Services/Commerce/RefundFeedbackEmailService",
            "Authorization/AppPermissions"
        ];

        string[] forbiddenResxSubstrings =
        [
            "100%",
            "物理匿名",
            "物理级匿名",
            "Physically anonymous",
            "physically anonymous",
            "绝不会关联",
            "绝不会关联到"
        ];

        foreach (var baseRel in resourceBases)
        {
            foreach (var locale in Expected28Locales)
            {
                var path = Path.Combine(ResourcesRoot, $"{baseRel}.{locale}.resx");
                foreach (var (key, val) in LoadResxMap(path))
                {
                    foreach (var bad in forbiddenSourcePhrases)
                    {
                        if (key.Contains(bad, StringComparison.OrdinalIgnoreCase))
                        {
                            violations.Add($"[{baseRel}.{locale}.resx] obsolete key contains '{bad}': {key}");
                        }
                    }

                    foreach (var bad in forbiddenResxSubstrings)
                    {
                        if (val.Contains(bad, StringComparison.OrdinalIgnoreCase))
                        {
                            violations.Add($"[{baseRel}.{locale}.resx] value contains '{bad}': {val}");
                        }
                    }
                }
            }
        }

        Assert.AreEqual(
            0,
            violations.Count,
            "Refund feedback exaggerated anonymity copy violations:\n" + string.Join("\n", violations.Take(30)));
    }

    [GeneratedRegex(@"@inject\s+IViewLocalizer\s+Localizer\b")]
    private static partial Regex ShadowedViewLocalizerRegex();

    [GeneratedRegex(@"\.([a-z]{2}-[A-Z]{2})\.resx$")]
    private static partial Regex LocaleSuffixRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]")]
    private static partial Regex CjkRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff]")]
    private static partial Regex HanCharacterRegex();

    [GeneratedRegex(@"[\u0400-\u04ff]")]
    private static partial Regex CyrillicRegex();

    [GeneratedRegex(@"[\u0600-\u06ff]")]
    private static partial Regex ArabicRegex();

    [GeneratedRegex(@"[\u0370-\u03ff\u1f00-\u1fff]")]
    private static partial Regex GreekRegex();

    [GeneratedRegex(@"[\u0e00-\u0e7f]")]
    private static partial Regex ThaiRegex();

    [GeneratedRegex(@"[\u0900-\u097f]")]
    private static partial Regex DevanagariRegex();

    [GeneratedRegex(@"[A-Za-z\u00C0-\u024F\u1E00-\u1EFF]")]
    private static partial Regex LatinLetterRegex();

    [GeneratedRegex(@"[ưƯơƠệỆộỘạẠảẢấẤầẦẩẨẫẪậẬắẮằẰẳẲẵẴặẶẻẺẽẼếẾềỀểỂễỄỉỈĩĨịỊỏỎốỐồỒổỔỗỖớỚờỜởỞỡỠợỢủỦũŨụỤứỨừỪửỬữỮựỰỳỲỷỶỹỸỵỴ]")]
    private static partial Regex VietnameseOnlyDiacriticRegex();

    [GeneratedRegex(@"[^\W\d_]+")]
    private static partial Regex LetterTokenRegex();

    [GeneratedRegex(@"[嘅唔喺啲咗佢冇嚟俾睇諗咁乜嗰噃㗎喇喎搵揀]|點樣|仲要|定係|邊個|點解|點算|呢個|呢度|入面|返嚟|我哋|你哋|佢哋|好靚|唔使|同埋|少少|都得|(?<![聯關體世水星色菜直旁派維確])係(?![統數列])")]
    private static partial Regex ColloquialCantoneseRegex();

    [GeneratedRegex(@"\{[0-9]+(?::[^}]+)?\}")]
    private static partial Regex FormatPlaceholderRegex();

    [GeneratedRegex(@"[a-z]{3,}")]
    private static partial Regex AsciiWordRegex();

    [GeneratedRegex(@"\b(\w{3,})(?:\s+\1){2,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex WordRepeatRegex();

    [GeneratedRegex(@"(.{4,25}?)\1{3,}")]
    private static partial Regex SubstringRepeatRegex();

    [GeneratedRegex(@"^[\s.\-_1=]+$")]
    private static partial Regex PunctOnlyRegex();

    [GeneratedRegex(@"\*\*[^*]+\*\*")]
    private static partial Regex MarkdownBoldRegex();

    [GeneratedRegex(@"&amp;(?:amp|lt|gt|quot|nbsp|#\d+);")]
    private static partial Regex DoubleEscapedEntityRegex();

    [GeneratedRegex(@"Localizer\[\s*""((?:\\.|[^""\\])*)""\s*(?:,|\])")]
    private static partial Regex ViewLocalizerKeyRegex();

    [GeneratedRegex(@"IStringLocalizer<([A-Za-z_][A-Za-z0-9_]*)>\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex TypedLocalizerDeclRegex();

    [GeneratedRegex(@"\b([A-Za-z_]?[A-Za-z0-9_]*[Ll]ocalizer)\[\s*""((?:\\.|[^""\\])*)""\s*(?:,|\])")]
    private static partial Regex AnyLocalizerKeyRegex();

    [GeneratedRegex(@"(?:Display\s*\([^)]*Name\s*=\s*""((?:\\.|[^""\\])*)""|ErrorMessage\s*=\s*""((?:\\.|[^""\\])*)"")")]
    private static partial Regex ModelDataAnnotationKeyRegex();

    [GeneratedRegex(@"(?:PageTitle|NavGroupName|CascadedLinksGroupName|LinkText)\s*=\s*""((?:\\.|[^""\\])*)""")]
    private static partial Regex DynamicTitleOrNavRegex();
}
