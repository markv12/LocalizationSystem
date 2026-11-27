using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

public class SteamContentTranslatorWindow : EditorWindow {
    [SerializeField] private string _csvPath = "";
    [SerializeField] private string _batchId = "";
    [SerializeField] private SteamContentType _contentType;
    [SerializeField] private LocalizationMasterDatabase _database;
    [SerializeField] private string _eventNotes = "";
    [SerializeField] private string _submittedBatchId;
    [SerializeField] private List<SubmittedSource> _submittedSources = new List<SubmittedSource>();
    [SerializeField] private string _submittedPath;
    [SerializeField] private SteamContentType _submittedType;
    [SerializeField] private bool _hasDocumentSnapshot;
    private string _status = "Ready";
    private bool _isProcessing;
    private Vector2 _scroll;
    private string _previewKey;
    private string _previewSummary = "";
    private int _previewRequestCount = -1;

    [Serializable]
    private class SubmittedSource {
        public string Key;
        public string Hash;
    }

    [MenuItem("Window/Localization/Steam Content Translator")]
    public static void ShowWindow() {
        GetWindow<SteamContentTranslatorWindow>("Steam Content Translator");
    }

    private void OnEnable() {
        titleContent = new GUIContent("Steam Content Translator");
        if (_database == null && AssetDatabase.FindAssets("t:LocalizationMasterDatabase").Length > 0)
            _database = LocalizationMasterDatabase.LoadDatabase();
    }

    private void OnGUI() {
        _scroll = EditorGUILayout.BeginScrollView(_scroll);
        using (new EditorGUI.DisabledScope(_isProcessing)) {
            GUILayout.Label("Steam Content Translator", EditorStyles.boldLabel);
            _database = (LocalizationMasterDatabase)EditorGUILayout.ObjectField("Master Database", _database, typeof(LocalizationMasterDatabase), false);
            if (_database == null) {
                EditorGUILayout.HelpBox("Select a Localization Master Database. Create one via Assets → Create → Localization → Master Database if needed.", MessageType.Info);
            } else {
                DrawTranslator();
            }
        }
        EditorGUILayout.Space(6);
        EditorGUILayout.HelpBox(_status, MessageType.Info);
        EditorGUILayout.EndScrollView();
    }

    private void DrawTranslator() {
        _contentType = (SteamContentType)EditorGUILayout.EnumPopup("Content Type", _contentType);
        EditorGUILayout.HelpBox(_contentType == SteamContentType.Event
            ? "Use Steam's event CSV export with field, language, value columns."
            : "Use Steam's store page CSV export with key, language, text columns. System requirements and Arabic store descriptions are skipped. Other selected languages are translated even when missing from the export.", MessageType.Info);
        EditorGUILayout.BeginHorizontal();
        string path = EditorGUILayout.TextField("CSV Path", _csvPath);
        if (GUILayout.Button("Browse", GUILayout.Width(60))) {
            string selected = EditorUtility.OpenFilePanel("Select Steam CSV", string.IsNullOrEmpty(_csvPath) ? Application.dataPath : Path.GetDirectoryName(_csvPath), "csv");
            if (!string.IsNullOrEmpty(selected)) path = selected;
        }
        if (path != _csvPath) { _csvPath = path; _eventNotes = ""; }
        EditorGUILayout.EndHorizontal();

        var serialized = new SerializedObject(_database);
        serialized.Update();
        EditorGUILayout.PropertyField(serialized.FindProperty("GameTitle"));
        EditorGUILayout.PropertyField(serialized.FindProperty("GameGenre"));
        EditorGUILayout.PropertyField(serialized.FindProperty("GameTone"));
        EditorGUILayout.PropertyField(serialized.FindProperty("GlobalContext"));
        EditorGUILayout.PropertyField(serialized.FindProperty("ProtectedNames"));
        EditorGUILayout.PropertyField(serialized.FindProperty("OpenAIModel"));
        EditorGUILayout.PropertyField(serialized.FindProperty("Effort"));
        EditorGUILayout.PropertyField(serialized.FindProperty("MaxCompletionTokens"));
        EditorGUILayout.PropertyField(serialized.FindProperty("TargetLanguages"), true);
        serialized.ApplyModifiedProperties();
        AssetDatabase.SaveAssetIfDirty(_database);
        if (_contentType == SteamContentType.Event) {
            EditorGUILayout.LabelField("Event Notes (optional)");
            _eventNotes = EditorGUILayout.TextArea(_eventNotes, GUILayout.MinHeight(50));
        }
        EditorGUILayout.Space(6);
        _batchId = EditorGUILayout.TextField("Batch ID", _batchId);
        if (!string.IsNullOrEmpty(_batchId) && (_submittedBatchId != _batchId || !_hasDocumentSnapshot))
            EditorGUILayout.HelpBox("This batch has no saved submission snapshot. Source changes and original target requests cannot be verified.", MessageType.Warning);
        RefreshPreview();
        if (!string.IsNullOrEmpty(_previewSummary))
            EditorGUILayout.HelpBox(_previewSummary, _previewRequestCount < 0 ? MessageType.Error : MessageType.Info);
        using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_csvPath))) {
            using (new EditorGUI.DisabledScope(_previewRequestCount <= 0)) {
                if (GUILayout.Button("Submit Batch")) SubmitBatch();
            }
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_batchId))) {
                if (GUILayout.Button("Check/Process Batch")) CheckAndProcessBatch();
            }
        }
    }

    private void RefreshPreview() {
        if (string.IsNullOrWhiteSpace(_csvPath)) {
            _previewKey = null;
            _previewSummary = "";
            _previewRequestCount = -1;
            return;
        }
        try {
            var file = new FileInfo(_csvPath);
            if (!file.Exists) throw new FileNotFoundException("CSV file not found.");
            string key = file.FullName + "|" + _contentType + "|" + file.LastWriteTimeUtc.Ticks + "|" + file.Length + "|"
                + string.Join(",", _database.TargetLanguages ?? new List<string>());
            if (_previewKey == key) return;
            _previewKey = key;
            var document = new SteamContentCsv(CSVParser.LoadFromPath(file.FullName), _contentType);
            var pending = SteamContentTranslation.GetPendingTranslations(document, _database);
            _previewRequestCount = pending.Count;
            _previewSummary = pending.Count == 0 ? "No translations needed for the selected languages."
                : $"{pending.Count} translation requests:\n" + string.Join("\n", pending.GroupBy(p => p.Language)
                    .Select(group => SteamLanguageList.GetDisplayName(group.Key) + ": " + group.Count()));
        } catch (Exception e) {
            _previewRequestCount = -1;
            _previewSummary = e.Message;
        }
    }

    private async void SubmitBatch() {
        _isProcessing = true;
        _status = "Submitting batch...";
        Repaint();
        try {
            string sourcePath = Path.GetFullPath(_csvPath);
            var type = _contentType;
            var document = new SteamContentCsv(CSVParser.LoadFromPath(sourcePath), type);
            var requests = SteamContentTranslation.CreateRequests(document, _database, _eventNotes);
            if (requests.Count == 0) { _status = "No translations needed for the selected languages."; return; }
            if (requests.Count > OpenAIBatchAPI.MaxRequests) throw new InvalidOperationException("A batch supports at most 50,000 requests.");
            var sources = requests.Select(r => new SubmittedSource {
                Key = r.CustomId,
                Hash = SteamContentTranslation.SourceHash(document, document.Entries[r.CustomId.Split('|')[0]]["english"], _database, _eventNotes)
            }).ToList();
            var apiKey = OpenAIBatchAPI.GetApiKey();
            if (string.IsNullOrEmpty(apiKey)) throw new InvalidOperationException("OPENAI_API_KEY missing in .env");
            string jsonlPath = Path.Combine(Path.GetTempPath(), $"translation_batch_{Guid.NewGuid():N}.jsonl");
            string batchId = await OpenAIBatchAPI.SubmitRequestsAsync(apiKey, requests, jsonlPath, "[Steam Translation]");
            _batchId = batchId;
            _submittedBatchId = batchId;
            _submittedSources = sources;
            _submittedPath = sourcePath;
            _submittedType = type;
            _hasDocumentSnapshot = true;
            _status = $"Batch submitted! ID: {_batchId}";
        } catch (Exception e) { _status = $"Error: {e.Message}"; }
        finally { _isProcessing = false; Repaint(); }
    }

    private async void CheckAndProcessBatch() {
        _isProcessing = true;
        _status = "Checking batch status...";
        Repaint();
        try {
            string sourcePath = Path.GetFullPath(_csvPath);
            if (_hasDocumentSnapshot && _submittedBatchId == _batchId &&
                (_submittedType != _contentType || !string.Equals(_submittedPath, sourcePath, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Select the original submitted CSV and content type before processing this batch.");
            var apiKey = OpenAIBatchAPI.GetApiKey();
            if (string.IsNullOrEmpty(apiKey)) throw new InvalidOperationException("OPENAI_API_KEY missing in .env");
            var status = await OpenAIBatchAPI.CheckBatchStatusAsync(apiKey, _batchId);
            if (status == null) {
                _status = "Could not retrieve the batch status. Check the Batch ID and the OpenAI error in the Console before using Check/Process Batch again.";
                return;
            }
            var results = await OpenAIBatchAPI.DownloadBatchResultsAsync(apiKey, status, $"[Steam Translation] Batch {_batchId}:", () => {
                _status = "Downloading results...";
                Repaint();
            });
            if (!status.IsTerminal) {
                _status = status.Errors != null && status.Errors.Count > 0
                    ? $"Batch {status.Status}. {string.Join("\n", status.Errors)}"
                    : $"Batch {status.Status}. Use Check/Process Batch again after it finishes.";
                return;
            }
            string summary = $"Batch {status.Status}. OpenAI returned {status.Completed} successful results out of {status.Total} requests and reported {status.Failed} failures.";
            if (string.IsNullOrEmpty(status.OutputFileId)) {
                _status = $"{summary}\nNo output file was available. Review the Console, then use Submit Batch with the current CSV to resubmit missing translations.";
                return;
            }
            if (!results.CanProcess) {
                _status = $"{summary}\nCould not download the output file. See the Console and use Check/Process Batch again to retry the download.";
                return;
            }
            var document = new SteamContentCsv(CSVParser.LoadFromPath(sourcePath), _contentType);
            int imported = MergeResults(document, results.Content);
            if (imported == 0) {
                _status = $"{summary}\nNo new translations were added. Review any skipped results in the Console before resubmitting missing translations.";
                return;
            }
            string outputPath = EditorUtility.SaveFilePanel("Save translated Steam CSV", Path.GetDirectoryName(sourcePath), Path.GetFileNameWithoutExtension(sourcePath) + "_translated", "csv");
            if (string.IsNullOrEmpty(outputPath)) { _status = "Export cancelled. Process the batch again to export its results."; return; }
            if (string.Equals(Path.GetFullPath(outputPath), sourcePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a different output filename to preserve the source CSV.");
            File.WriteAllText(outputPath, CSVParser.WriteToString(document.Export(), CSVParser.Delimiter.Comma), new UTF8Encoding(true));
            AssetDatabase.Refresh();
            _status = $"{summary}\nExported {imported} translations to {outputPath}";
            if (status.Failed > 0 || status.Completed > imported || status.Status != "completed")
                _status += "\nReview the Console for any failed or skipped results. To retry missing translations, select this exported CSV and use Submit Batch.";
        } catch (Exception e) { _status = $"Error: {e.Message}"; }
        finally { _isProcessing = false; Repaint(); }
    }

    private int MergeResults(SteamContentCsv document, string jsonContent) {
        int imported = 0;
        string prefix = $"[Steam Translation] Batch {_batchId}";
        var allowed = new HashSet<string>(SteamContentTranslation.GetPendingTranslations(document, _database)
            .Select(item => item.Key + "|" + item.Language), StringComparer.Ordinal);
        foreach (string line in jsonContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
            try {
                var result = OpenAIJson.ReadBatchResult(line);
                string id = result.custom_id;
                if (!OpenAITranslationModels.TryReadText(result, out string translation, out string error)) {
                    Debug.LogWarning($"{prefix} skipped ({OpenAIBatchAPI.DescribeRequest(result)}). {error}");
                    continue;
                }
                string[] parts = (id ?? "").Split('|');
                if (parts.Length != 2 || !document.Entries.TryGetValue(parts[0], out var languages) || !languages.TryGetValue("english", out string source)) {
                    Debug.LogWarning($"{prefix} skipped ({id}). The request does not match an English source row. Check that the batch matches this CSV.");
                    continue;
                }
                if (!allowed.Contains(parts[0] + "|" + SteamContentCsv.NormalizeLanguage(parts[1]))) {
                    Debug.LogWarning($"{prefix} skipped ({id}). The field and language are outside the selected translation scope or the CSV already has a translation.");
                    continue;
                }
                if (_hasDocumentSnapshot && _submittedBatchId == _batchId && !string.IsNullOrEmpty(_batchId)) {
                    var snapshot = _submittedSources.Find(s => s.Key == id);
                    string hash = SteamContentTranslation.SourceHash(document, source, _database, _eventNotes);
                    if (snapshot == null || snapshot.Hash != hash) {
                        Debug.LogWarning($"{prefix} skipped ({id}). The source or translation guidance differs from the submission, or the request is missing from the submission snapshot. Submit the current CSV to translate any missing entries.");
                        continue;
                    }
                }
                if (!_database.PreservesProtectedNames(source, translation, out error) ||
                    !document.TryAddTranslation(parts[0], parts[1], translation, out error)) {
                    Debug.LogWarning($"{prefix} skipped ({id}). {error} Retry the affected translation or correct it manually before importing into Steam.");
                    continue;
                }
                imported++;
            } catch (Exception e) { Debug.LogWarning($"{prefix} could not read an output line. Review the batch in the OpenAI dashboard if a translation is still missing.\n{e.Message}"); }
        }
        return imported;
    }
}
