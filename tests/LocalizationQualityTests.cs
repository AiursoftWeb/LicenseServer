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

    [TestMethod]
    public void AllLocalizerKeysUsedInSourceExistInAll28Locales()
    {
        var sourceTargets = new List<(string SourcePath, string ResourceBaseRelative)>();
        foreach (var view in Directory.GetFiles(ViewsRoot, "*.cshtml", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(SourceRoot, view).Replace('\\', '/');
            if (rel.EndsWith("_ViewImports.cshtml", StringComparison.Ordinal) ||
                rel.EndsWith("_ViewStart.cshtml", StringComparison.Ordinal))
            {
                continue;
            }

            sourceTargets.Add((view, rel[..^".cshtml".Length]));
        }

        var controllersRoot = Path.Combine(SourceRoot, "Controllers");
        foreach (var ctrl in Directory.GetFiles(controllersRoot, "*.cs", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(SourceRoot, ctrl).Replace('\\', '/');
            sourceTargets.Add((ctrl, rel[..^".cs".Length]));
        }

        var orderEmailSvc = Path.Combine(SourceRoot, "Services", "Commerce", "OrderEmailService.cs");
        sourceTargets.Add((orderEmailSvc, "Services/Commerce/OrderEmailService"));

        var viewModelArgsInjector = Path.Combine(SourceRoot, "Services", "ViewModelArgsInjector.cs");
        sourceTargets.Add((viewModelArgsInjector, "Services/ViewModelArgsInjector"));

        var missing = new List<string>();
        foreach (var (sourcePath, resBaseRel) in sourceTargets)
        {
            var content = File.ReadAllText(sourcePath);
            var keys = AnyLocalizerKeyRegex().Matches(content)
                .Select(m => m.Groups[1].Value
                    .Replace("\\\"", "\"")
                    .Replace("\\'", "'")
                    .Replace("\\n", "\n")
                    .Replace("\\\\", "\\"))
                .Distinct(StringComparer.Ordinal)
                .ToList();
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

                var doc = XDocument.Load(resxPath);
                var map = doc.Root!.Elements("data")
                    .Where(e => !string.IsNullOrWhiteSpace(e.Attribute("name")?.Value))
                    .ToDictionary(
                        e => e.Attribute("name")!.Value,
                        e => e.Element("value")?.Value ?? string.Empty,
                        StringComparer.Ordinal);

                foreach (var key in keys)
                {
                    if (!map.TryGetValue(key, out var val) || string.IsNullOrWhiteSpace(val))
                    {
                        missing.Add($"[{resBaseRel}.{locale}.resx] missing key: {key}");
                    }
                }
            }
        }

        Assert.AreEqual(
            0,
            missing.Count,
            $"Missing Localizer keys across 28 locales ({missing.Count} total):\n" + string.Join("\n", missing.Take(30)));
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
                     baseRel.StartsWith("Services/", StringComparison.Ordinal))
            {
                var csPath = Path.Combine(SourceRoot, $"{baseRel}.cs");
                if (!File.Exists(csPath))
                {
                    orphans.Add(rel);
                }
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

    [GeneratedRegex(@"(?:Localizer|localizer|emailLocalizer)\[\s*""((?:\\.|[^""\\])*)""\s*(?:,|\])")]
    private static partial Regex AnyLocalizerKeyRegex();
}
