using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using TextCoreFontAsset = UnityEngine.TextCore.Text.FontAsset;
using Object = UnityEngine.Object;

public static class LocalizationFontAudit {
    private const string LogPrefix = "[Localization Font Audit]";
    private const int SampleSize = 12;
    private static readonly Regex MarkupAndPlaceholders = new Regex(
        @"</?[A-Za-z][A-Za-z0-9_-]*(?:[=:\s][^<>]*)?/?>|<#[a-fA-F0-9]{3,8}>|" +
        @"(?<!\{)\{(?:\d+(?:\s*,\s*-?\d+)?(?::[^{}]*)?|[A-Za-z]+\d*)\}(?!\})");

    private static readonly Dictionary<int, string> PunctuationAlternatives = new Dictionary<int, string> {
        ['‘'] = "'", ['’'] = "'", ['‚'] = "'",
        ['“'] = "\"", ['”'] = "\"", ['„'] = "\"", ['«'] = "\"", ['»'] = "\"",
        ['–'] = "-", ['—'] = "-", ['…'] = "..."
    };

    private enum Coverage { Covered, RebuildAtlas, SourceUnavailable, Missing }

    private sealed class LocaleText {
        public readonly string Code;
        public readonly SortedSet<int> Glyphs = new SortedSet<int>();
        public readonly List<(string Key, string Text)> Texts = new List<(string, string)>();

        public LocaleText(string code) => Code = code;

        public void Add(string key, string text) {
            string visible = MarkupAndPlaceholders.Replace(RTLHelper.Shape(text, Code) ?? string.Empty, string.Empty);
            Texts.Add((key, visible));
            AddCharacters(visible, Glyphs);
        }
    }

    [MenuItem("Tools/Localization/Audit Primary Font Coverage")]
    public static void Run() {
        FontLocalizationSettings settings = FontLocalizationSettings.Instance;
        if (settings == null) {
            Debug.LogWarning(LogPrefix + " Create a FontLocalizationSettings resource first.");
            return;
        }

        var (locales, fonts) = Scan(settings.english, forReport: true);
        if (fonts.Length == 0) {
            Debug.LogWarning(LogPrefix + " Assign primary font assets first.", settings);
            return;
        }

        var summary = new Dictionary<string, List<string>>();
        foreach (var locale in locales) {
            var report = new StringBuilder($"{LogPrefix} {locale.Code} · {locale.Glyphs.Count} characters");
            var selected = settings.SettingForLanguage(locale.Code);
            if (selected.FontAsset != null) report.Append(" · TMP ").Append(selected.FontAsset.name);
            if (selected.uiToolkitFont != null) report.Append(" · UI Toolkit ").Append(selected.uiToolkitFont.name);
            foreach (var font in fonts) font.AppendReport(report, locale.Glyphs);
            string assessment = AppendPunctuationReview(report, locale.Glyphs, locale.Texts, fonts);
            if (!summary.TryGetValue(assessment, out var group)) summary[assessment] = group = new List<string>();
            group.Add(locale.Code);
            Debug.Log(report.ToString(), settings);
        }
        string assetLabel = fonts.Length == 1 ? "asset" : "assets";
        var overview = new StringBuilder($"{LogPrefix} Audited {locales.Count} locales and {fonts.Length} primary font {assetLabel}.");
        foreach (var group in summary) {
            overview.Append("\n  ").Append(group.Key).Append(" (").Append(group.Value.Count).Append(") ");
            overview.AppendJoin(", ", group.Value);
        }
        Debug.Log(overview.ToString(), settings);
    }

    internal static void BakeCoverage() {
        FontLocalizationSettings settings = FontLocalizationSettings.Instance;
        if (settings == null) return;

        var (locales, fonts) = Scan(settings.english, forReport: false);
        var coverage = locales.Select(locale => new KeyValuePair<string, bool>(
            locale.Code, locale.Glyphs.All(codePoint => fonts.All(font => font.CoverageFor(codePoint) == Coverage.Covered))));
        if (!settings.UpdateBakedCoverage(coverage)) return;
        EditorUtility.SetDirty(settings);
        AssetDatabase.SaveAssetIfDirty(settings);
    }

    private static (List<LocaleText> Locales, FontCoverage[] Fonts) Scan(
        FontLocalizationSettings.FontLocalizationSetting primary, bool forReport) {
        Object[] assets = { primary.FontAsset, primary.titleFont, primary.paragraphFont,
            primary.uiToolkitFont, primary.titleUIToolkitFont, primary.paragraphUIToolkitFont };
        var distinctAssets = assets.Where(asset => asset != null).Distinct().ToArray();
        var locales = new List<LocaleText>();
        if (distinctAssets.Length == 0) return (locales, Array.Empty<FontCoverage>());

        var list = Resources.Load<LanguageListAsset>(Localizer.LANGUAGE_LIST_KEY);
        var codes = (list?.LanguageCodes ?? Array.Empty<string>()).Append(Localizer.DEFAULT_LANGUAGE)
            .Where(code => !string.IsNullOrEmpty(code)).Distinct(StringComparer.OrdinalIgnoreCase);
        var english = LoadLanguage(Localizer.DEFAULT_LANGUAGE);
        foreach (string code in codes) {
            var translations = string.Equals(code, Localizer.DEFAULT_LANGUAGE, StringComparison.OrdinalIgnoreCase)
                ? english : LoadLanguage(code);
            if (translations == null) {
                if (forReport) Debug.LogWarning($"{LogPrefix} No baked text for {code}.");
                continue;
            }

            var locale = new LocaleText(code);
            locale.Add("language display name", SteamLanguageList.GetDisplayName(code));
            foreach (var entry in translations) locale.Add(entry.Key, entry.Value);
            if (english != null) {
                foreach (var entry in english) {
                    if (!translations.ContainsKey(entry.Key)) locale.Add(entry.Key + " (English fallback)", entry.Value);
                }
            }
            locales.Add(locale);
        }

        var required = new HashSet<int>(locales.SelectMany(locale => locale.Glyphs));
        if (forReport) required.UnionWith(PunctuationAlternatives.Values.SelectMany(text => text.Select(character => (int)character)));
        FontEngine.InitializeFontEngine();
        return (locales, distinctAssets.Select(asset => new FontCoverage(asset, required)).ToArray());
    }

    private static string AppendPunctuationReview(StringBuilder report, IEnumerable<int> glyphs,
        List<(string Key, string Text)> texts, FontCoverage[] fonts) {
        bool needsRebuild = false;
        bool hasOtherGaps = false;
        bool hasPunctuationEdits = false;
        foreach (int codePoint in glyphs) {
            Coverage coverage = (Coverage)fonts.Max(font => (int)font.CoverageFor(codePoint));
            if (coverage == Coverage.Covered) continue;
            if (coverage == Coverage.RebuildAtlas) {
                needsRebuild = true;
                continue;
            }
            if (!PunctuationAlternatives.TryGetValue(codePoint, out string alternative)
                || alternative.Any(character => fonts.Any(font => font.CoverageFor(character) != Coverage.Covered))) {
                hasOtherGaps = true;
                continue;
            }

            if (!hasPunctuationEdits) report.Append("\n  Punctuation to review");
            hasPunctuationEdits = true;
            string original = char.ConvertFromUtf32(codePoint);
            var keys = texts.Where(entry => entry.Text.Contains(original)).Select(entry => entry.Key).ToList();
            report.Append("\n    U+").Append(codePoint.ToString("X4")).Append(" ").Append(original)
                .Append(" → ").Append(alternative).Append(" (").Append(keys.Count)
                .Append(keys.Count == 1 ? " entry) " : " entries) ");
            report.AppendJoin(", ", keys.Take(SampleSize));
            if (keys.Count > SampleSize) report.Append(", …");
        }

        if (hasOtherGaps) return "Other glyph gaps or unverified coverage";
        if (hasPunctuationEdits) return needsRebuild ? "Punctuation review and atlas rebuild" : "Punctuation review only";
        return needsRebuild ? "Atlas rebuild only" : "Covered by primary fonts";
    }

    private static Dictionary<string, string> LoadLanguage(string code) =>
        Resources.Load<LanguageData>("Languages/" + code)?.ToDictionary();

    private static void AddCharacters(string text, ISet<int> characters) {
        for (int i = 0; i < text.Length; i++) {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, i);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            if (char.IsSurrogatePair(text, i)) {
                characters.Add(char.ConvertToUtf32(text, i));
                i++;
            } else {
                characters.Add(text[i]);
            }
        }
    }

    private static Font FindSource(SerializedObject serialized) {
        var source = serialized.FindProperty("m_SourceFontFile")?.objectReferenceValue as Font;
        if (source != null) return source;

        string guid = serialized.FindProperty("m_SourceFontFileGUID")?.stringValue;
        return string.IsNullOrEmpty(guid) ? null : AssetDatabase.LoadAssetAtPath<Font>(AssetDatabase.GUIDToAssetPath(guid));
    }

    private sealed class FontCoverage {
        private readonly string label;
        private readonly bool isDynamic;
        private readonly HashSet<int> atlas;
        private readonly HashSet<int> source;

        public FontCoverage(Object asset, IEnumerable<int> required) {
            UnityEngine.TextCore.FaceInfo face;
            if (asset is TMP_FontAsset tmp) {
                label = "TMP " + asset.name;
                isDynamic = tmp.atlasPopulationMode != AtlasPopulationMode.Static;
                face = tmp.faceInfo;
                atlas = new HashSet<int>(tmp.characterTable.Select(character => (int)character.unicode));
            } else {
                var ui = (TextCoreFontAsset)asset;
                label = "UI Toolkit " + asset.name;
                isDynamic = ui.atlasPopulationMode != UnityEngine.TextCore.Text.AtlasPopulationMode.Static;
                face = ui.faceInfo;
                atlas = new HashSet<int>(ui.characterTable.Select(character => (int)character.unicode));
            }

            var serialized = new SerializedObject(asset);
            Font font = FindSource(serialized);
            int faceIndex = serialized.FindProperty("m_FaceInfo.m_FaceIndex")?.intValue ?? 0;
            if (font == null || FontEngine.LoadFontFace(font, Math.Max(1, face.pointSize), faceIndex) != FontEngineError.Success) return;

            source = new HashSet<int>(required.Where(codePoint =>
                FontEngine.TryGetGlyphWithUnicodeValue((uint)codePoint, GlyphLoadFlags.LOAD_NO_BITMAP, out var glyph)
                && glyph.index != 0));
        }

        public Coverage CoverageFor(int codePoint) {
            // Dynamic atlas data can be cleared for the player build. Verify its source.
            if (!isDynamic && atlas.Contains(codePoint)) return Coverage.Covered;
            if (source == null) return Coverage.SourceUnavailable;
            if (!source.Contains(codePoint)) return Coverage.Missing;
            return isDynamic ? Coverage.Covered : Coverage.RebuildAtlas;
        }

        public void AppendReport(StringBuilder report, IEnumerable<int> required) {
            report.Append("\n  ").Append(label).Append(isDynamic ? " (dynamic)" : " (static)");
            var gaps = required.GroupBy(CoverageFor).Where(group => group.Key != Coverage.Covered);
            bool hasGaps = false;
            foreach (var gap in gaps) {
                hasGaps = true;
                string message = gap.Key switch {
                    Coverage.RebuildAtlas => "Available in source, needs atlas rebuild",
                    Coverage.SourceUnavailable => "Absent from atlas, source unavailable",
                    _ => "Absent from source and atlas"
                };
                AppendMissing(report, message, gap.ToList());
            }
            if (!hasGaps) report.Append(isDynamic ? " · covered by source" : " · covered by atlas");
        }

        private static void AppendMissing(StringBuilder report, string message, List<int> missing) {
            report.Append("\n    ").Append(message).Append(" (").Append(missing.Count).Append(") ");
            report.AppendJoin(", ", missing.Take(SampleSize).Select(codePoint => $"U+{codePoint:X4} {char.ConvertFromUtf32(codePoint).Trim()}"));
            if (missing.Count > SampleSize) report.Append(", …");
        }
    }
}
