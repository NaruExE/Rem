using System.Globalization;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using REM.Models;

namespace REM.Services;

/// <summary>
/// Lazy-loaded offline ONNX semantic embedding scorer using quantized all-MiniLM-L6-v2 (~23 MB on disk).
/// Maintains 0 MB RAM when idle by disabling CPU memory arenas and unloading immediately after generation or idle timeout.
/// </summary>
public sealed class SpotifyMoodOnnxService : IDisposable
{
    public const string ModelDownloadUrl = "https://huggingface.co/Xenova/all-MiniLM-L6-v2/resolve/main/onnx/model_quantized.onnx";
    public const string VocabDownloadUrl = "https://huggingface.co/Xenova/all-MiniLM-L6-v2/resolve/main/vocab.txt";

    private const int MaxSeqLen = 256;
    private const long MinModelBytes = 5_000_000;
    private const long MinVocabBytes = 50_000;
    private const int IdleUnloadMs = 12_000;

    private static readonly (string Name, string[] Prototypes)[] AnchorDefinitions =
    [
        ("Heartbreak", [
            "heartbreak breakup crying over an ex partner who left me alone in emotional pain",
            "my heart is broken, it hurts me too when things go wrong with you, I still miss him or her",
            "grieving lost love, tears falling, cannot get over the breakup without you"
        ]),
        ("Yearning", [
            "I waited so long for someone like you, out of my league, more than just a dream",
            "bittersweet indie longing, remembering an ex partner, smoking cigarettes thinking about them",
            "tender devotion, live a quiet life with you, my favorite person I could never lose",
            "daydreaming and pining for a crush or ex boyfriend or girlfriend, hazy lonely nostalgia"
        ]),
        ("Romance", [
            "romantic love song about kissing, holding hands, falling deeply in love forever",
            "adoring my lover, sweetheart, so lucky to be loved, just my type, passionate romantic devotion",
            "wanting to hold you close in my arms tonight, crazy in love with him or her"
        ]),
        ("GroovyPlayful", [
            "funky groovy dance beat, playful upbeat pop storytelling, moving on the dance floor",
            "fun theatrical pop groove, club party rhythm, disco bounce, dancing all night",
            "goofy catchy funk pop energy, confident groove, dancing to the music and DJ"
        ]),
        ("Motivation", [
            "grinding hard every day, gym workout intensity, rising stronger from struggle to victory",
            "hustle ambition success champion trophy, overcoming haters and obstacles with power",
            "never giving up, chasing greatness and dreams, unstoppable energy and determination"
        ]),
        ("HappyCarefree", [
            "feeling happy and carefree, bright sunshine good vibes, smiling and enjoying life",
            "pure joy celebration, upbeat cheerful energy, feeling alive and free",
            "positive optimistic summer mood, laughing with friends, good times"
        ]),
        ("CalmFocus", [
            "peaceful calm relaxing atmosphere, gentle chill lo-fi groove, clear quiet mind",
            "ambient study focus flow state, serene tranquil breeze, mellow instrumental vibe",
            "soft restful calm mood, slow breathing, peaceful reset without drama"
        ])
    ];

    private readonly DatabaseService _database;
    private readonly ActionLogService _actionLog;
    private readonly object _sessionLock = new();
    private readonly Timer _idleTimer;

    private InferenceSession? _session;
    private Dictionary<string, int>? _vocab;
    private Dictionary<string, float[]>? _anchorVectors;
    private int _padId;
    private int _unkId = 100;
    private int _clsId = 101;
    private int _sepId = 102;
    private bool _hasTokenTypeIds;
    private bool _loggedLoadFailure;
    private bool _isDownloading;
    private bool _disposed;

    public SpotifyMoodOnnxService(DatabaseService database, ActionLogService actionLog)
    {
        _database = database;
        _actionLog = actionLog;

        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "REM", "Models", "all-MiniLM-L6-v2");
        ModelFolder = baseDir;
        ModelPath = Path.Combine(baseDir, "model_quantized.onnx");
        VocabPath = Path.Combine(baseDir, "vocab.txt");

        _idleTimer = new Timer(_ => UnloadSession(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public string ModelFolder { get; }
    public string ModelPath { get; }
    public string VocabPath { get; }

    public bool IsDownloading => _isDownloading;

    public bool IsModelDownloaded
    {
        get
        {
            try
            {
                if (!File.Exists(ModelPath) || !File.Exists(VocabPath))
                {
                    return false;
                }

                return new FileInfo(ModelPath).Length >= MinModelBytes &&
                       new FileInfo(VocabPath).Length >= MinVocabBytes;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool IsEnabled
    {
        get
        {
            var raw = _database.GetSetting(DatabaseService.KeySpotifyMoodOnnxEnabled);
            return string.IsNullOrWhiteSpace(raw) || !bool.TryParse(raw, out var enabled) || enabled;
        }
    }

    public bool IsReadyForInference => !_disposed && IsModelDownloaded && IsEnabled;

    public bool IsSessionLoaded
    {
        get
        {
            lock (_sessionLock)
            {
                return _session is not null;
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        _database.SaveSetting(DatabaseService.KeySpotifyMoodOnnxEnabled, enabled.ToString());
        if (!enabled)
        {
            UnloadSession();
        }
    }

    public async Task DownloadModelAsync(
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (_disposed || _isDownloading)
        {
            return;
        }

        _isDownloading = true;
        var vocabTmp = VocabPath + ".tmp";
        var modelTmp = ModelPath + ".tmp";

        try
        {
            Directory.CreateDirectory(ModelFolder);
            CleanupTempFiles(vocabTmp, modelTmp);

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(6) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("REM/1.1");

            // 1. Download vocab.txt (~232 KB)
            await DownloadFileAtomicAsync(
                http, VocabDownloadUrl, vocabTmp, VocabPath, MinVocabBytes,
                reportedProgress: null, ct).ConfigureAwait(false);
            progress?.Report(0.02);

            // 2. Download quantized ONNX (~23 MB)
            await DownloadFileAtomicAsync(
                http, ModelDownloadUrl, modelTmp, ModelPath, MinModelBytes,
                p => progress?.Report(0.02 + p * 0.98), ct).ConfigureAwait(false);

            _loggedLoadFailure = false;
            SetEnabled(true);
            progress?.Report(1.0);
            _actionLog.Log("Spotify", "Downloaded offline ONNX Mood model (all-MiniLM-L6-v2 quantized)");
        }
        catch (Exception ex)
        {
            CleanupTempFiles(vocabTmp, modelTmp);
            _actionLog.Log("Warning", $"Failed to download ONNX Mood model: {ex.Message}");
            throw;
        }
        finally
        {
            _isDownloading = false;
        }
    }

    public void DeleteModel()
    {
        UnloadSession();
        try
        {
            if (Directory.Exists(ModelFolder))
            {
                Directory.Delete(ModelFolder, recursive: true);
            }

            _actionLog.Log("Spotify", "Removed offline ONNX Mood model files");
        }
        catch (Exception ex)
        {
            _actionLog.Log("Warning", $"Could not delete ONNX model folder: {ex.Message}");
        }
    }

    public SpotifyMoodSemanticScores? ScoreTrack(
        string title,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> prioritizedLines)
    {
        if (!IsReadyForInference || prioritizedLines.Count == 0)
        {
            return null;
        }

        var prompt = BuildTrackPrompt(title, tags, prioritizedLines);
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return null;
        }

        try
        {
            lock (_sessionLock)
            {
                if (!EnsureSessionLoadedLocked())
                {
                    return null;
                }

                var trackVec = EmbedTextLocked(prompt);
                if (trackVec is null || _anchorVectors is null)
                {
                    return null;
                }

                var scores = new SpotifyMoodSemanticScores(
                    Heartbreak: DotProduct(trackVec, _anchorVectors["Heartbreak"]),
                    Yearning: DotProduct(trackVec, _anchorVectors["Yearning"]),
                    Romance: DotProduct(trackVec, _anchorVectors["Romance"]),
                    GroovyPlayful: DotProduct(trackVec, _anchorVectors["GroovyPlayful"]),
                    Motivation: DotProduct(trackVec, _anchorVectors["Motivation"]),
                    HappyCarefree: DotProduct(trackVec, _anchorVectors["HappyCarefree"]),
                    CalmFocus: DotProduct(trackVec, _anchorVectors["CalmFocus"]),
                    UsedOnnx: true);

                try
                {
                    _idleTimer.Change(IdleUnloadMs, Timeout.Infinite);
                }
                catch (ObjectDisposedException)
                {
                }

                return scores;
            }
        }
        catch (Exception ex)
        {
            if (!_loggedLoadFailure)
            {
                _loggedLoadFailure = true;
                _actionLog.Log("Warning", $"ONNX Mood inference fell back to heuristic: {ex.Message}");
            }

            UnloadSession();
            return null;
        }
    }

    public void UnloadSession()
    {
        try
        {
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }

        var hadSession = false;
        lock (_sessionLock)
        {
            if (_session is not null)
            {
                hadSession = true;
                _session.Dispose();
                _session = null;
            }

            _vocab = null;
            _anchorVectors = null;
        }

        if (hadSession && !_disposed)
        {
            MemoryTrimService.ScheduleTrim(delayMs: 250);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _idleTimer.Dispose();
        UnloadSession();
        GC.SuppressFinalize(this);
    }

    private bool EnsureSessionLoadedLocked()
    {
        if (_session is not null && _vocab is not null && _anchorVectors is not null)
        {
            return true;
        }

        if (!IsReadyForInference)
        {
            return false;
        }

        var vocab = LoadVocab(VocabPath);
        if (vocab.Count < 1000)
        {
            return false;
        }

        var options = new SessionOptions
        {
            EnableCpuMemArena = false,
            EnableMemoryPattern = true,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };

        InferenceSession? session = null;
        try
        {
            session = new InferenceSession(ModelPath, options);
            _vocab = vocab;
            _padId = vocab.TryGetValue("[PAD]", out var pid) ? pid : 0;
            _unkId = vocab.TryGetValue("[UNK]", out var uid) ? uid : 100;
            _clsId = vocab.TryGetValue("[CLS]", out var cid) ? cid : 101;
            _sepId = vocab.TryGetValue("[SEP]", out var sid) ? sid : 102;
            _hasTokenTypeIds = session.InputMetadata.ContainsKey("token_type_ids");
            _session = session;

            var anchors = new Dictionary<string, float[]>(AnchorDefinitions.Length, StringComparer.Ordinal);
            foreach (var (name, prototypes) in AnchorDefinitions)
            {
                float[]? sum = null;
                foreach (var proto in prototypes)
                {
                    var vec = EmbedTextLocked(proto);
                    if (vec is null) continue;
                    sum ??= new float[vec.Length];
                    for (var i = 0; i < vec.Length; i++)
                    {
                        sum[i] += vec[i];
                    }
                }

                if (sum is null)
                {
                    UnloadSessionLockedOnly();
                    return false;
                }

                L2NormalizeInPlace(sum);
                anchors[name] = sum;
            }

            _anchorVectors = anchors;
            return true;
        }
        catch
        {
            session?.Dispose();
            options.Dispose();
            UnloadSessionLockedOnly();
            throw;
        }
        finally
        {
            if (_session is not null)
            {
                options.Dispose();
            }
        }
    }

    private void UnloadSessionLockedOnly()
    {
        _session?.Dispose();
        _session = null;
        _vocab = null;
        _anchorVectors = null;
    }

    private float[]? EmbedTextLocked(string text)
    {
        if (_session is null || _vocab is null)
        {
            return null;
        }

        var tokenIds = TokenizeWordPiece(text, _vocab);
        var seqLen = tokenIds.Count;
        if (seqLen < 2)
        {
            return null;
        }

        var inputIds = new DenseTensor<long>([1, seqLen]);
        var attentionMask = new DenseTensor<long>([1, seqLen]);
        for (var i = 0; i < seqLen; i++)
        {
            inputIds[0, i] = tokenIds[i];
            attentionMask[0, i] = 1L;
        }

        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attentionMask)
        };

        DenseTensor<long>? tokenTypeIds = null;
        if (_hasTokenTypeIds)
        {
            tokenTypeIds = new DenseTensor<long>([1, seqLen]);
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypeIds));
        }

        using var outputs = _session.Run(inputs);
        var first = outputs.FirstOrDefault();
        if (first is null)
        {
            return null;
        }

        var tensor = first.AsTensor<float>();
        var dims = tensor.Dimensions;
        if (dims.Length == 3)
        {
            var outTokens = dims[1];
            var hiddenSize = dims[2];
            if (outTokens <= 0 || hiddenSize <= 0) return null;

            var pooled = new float[hiddenSize];
            for (var t = 0; t < outTokens; t++)
            {
                for (var h = 0; h < hiddenSize; h++)
                {
                    pooled[h] += tensor[0, t, h];
                }
            }

            var inv = 1.0f / outTokens;
            for (var h = 0; h < hiddenSize; h++)
            {
                pooled[h] *= inv;
            }

            L2NormalizeInPlace(pooled);
            return pooled;
        }

        if (dims.Length == 2)
        {
            var hiddenSize = dims[1];
            if (hiddenSize <= 0) return null;
            var vec = new float[hiddenSize];
            for (var h = 0; h < hiddenSize; h++)
            {
                vec[h] = tensor[0, h];
            }

            L2NormalizeInPlace(vec);
            return vec;
        }

        return null;
    }

    private List<int> TokenizeWordPiece(string text, Dictionary<string, int> vocab)
    {
        var ids = new List<int>(64) { _clsId };
        var preTokens = BasicTokenize(text);

        foreach (var word in preTokens)
        {
            if (ids.Count >= MaxSeqLen - 1)
            {
                break;
            }

            if (vocab.TryGetValue(word, out var exactId))
            {
                ids.Add(exactId);
                continue;
            }

            if (word.Length > 80)
            {
                ids.Add(_unkId);
                continue;
            }

            var start = 0;
            var isBad = false;
            var subTokens = new List<int>(4);

            while (start < word.Length)
            {
                var end = word.Length;
                var curSubId = -1;

                while (start < end)
                {
                    var slice = word[start..end];
                    var candidate = start > 0 ? "##" + slice : slice;
                    if (vocab.TryGetValue(candidate, out var pieceId))
                    {
                        curSubId = pieceId;
                        break;
                    }

                    end--;
                }

                if (curSubId < 0)
                {
                    isBad = true;
                    break;
                }

                subTokens.Add(curSubId);
                start = end;
            }

            if (isBad)
            {
                ids.Add(_unkId);
            }
            else
            {
                foreach (var sub in subTokens)
                {
                    if (ids.Count >= MaxSeqLen - 1) break;
                    ids.Add(sub);
                }
            }
        }

        ids.Add(_sepId);
        return ids;
    }

    private static List<string> BasicTokenize(string text)
    {
        var decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var cleanSb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                cleanSb.Append(ch);
            }
        }

        var normalized = cleanSb.ToString().Normalize(NormalizationForm.FormC);
        var tokens = new List<string>(64);
        var cur = new StringBuilder(16);

        void Flush()
        {
            if (cur.Length > 0)
            {
                tokens.Add(cur.ToString());
                cur.Clear();
            }
        }

        foreach (var ch in normalized)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                Flush();
            }
            else if (char.IsPunctuation(ch) || char.IsSymbol(ch))
            {
                Flush();
                tokens.Add(ch.ToString());
            }
            else
            {
                cur.Append(ch);
            }
        }

        Flush();
        return tokens;
    }

    private static string BuildTrackPrompt(
        string title,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> prioritizedLines)
    {
        var sb = new StringBuilder(960);
        if (!string.IsNullOrWhiteSpace(title))
        {
            sb.Append("Title: ").Append(title.Trim()).Append(". ");
        }

        if (tags.Count > 0)
        {
            sb.Append("Style: ").Append(string.Join(", ", tags.Take(6))).Append(". ");
        }

        sb.Append("Lyrics: ");
        foreach (var line in prioritizedLines)
        {
            if (sb.Length + line.Length + 3 > 900)
            {
                break;
            }

            sb.Append(line).Append(" / ");
        }

        return sb.ToString().Trim();
    }

    private static Dictionary<string, int> LoadVocab(string vocabPath)
    {
        var map = new Dictionary<string, int>(32_000, StringComparer.Ordinal);
        using var reader = new StreamReader(vocabPath, Encoding.UTF8);
        var idx = 0;
        while (reader.ReadLine() is { } line)
        {
            map[line] = idx++;
        }

        return map;
    }

    private static void L2NormalizeInPlace(float[] vec)
    {
        double sumSq = 0;
        for (var i = 0; i < vec.Length; i++)
        {
            sumSq += vec[i] * (double)vec[i];
        }

        if (sumSq <= 1e-12)
        {
            return;
        }

        var invNorm = (float)(1.0 / Math.Sqrt(sumSq));
        for (var i = 0; i < vec.Length; i++)
        {
            vec[i] *= invNorm;
        }
    }

    private static double DotProduct(float[] a, float[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        double sum = 0;
        for (var i = 0; i < len; i++)
        {
            sum += a[i] * (double)b[i];
        }

        return sum;
    }

    private static async Task DownloadFileAtomicAsync(
        HttpClient http,
        string url,
        string tempPath,
        string finalPath,
        long minBytes,
        Action<double>? reportedProgress,
        CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength ?? 23_500_000L;
        await using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var local = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[65_536];
            long received = 0;
            var lastReport = DateTime.MinValue;

            while (true)
            {
                var read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;

                await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;

                if (reportedProgress is not null)
                {
                    var now = DateTime.UtcNow;
                    if ((now - lastReport).TotalMilliseconds >= 120)
                    {
                        lastReport = now;
                        reportedProgress(Math.Clamp(received / (double)Math.Max(1, totalBytes), 0.0, 0.99));
                    }
                }
            }
        }

        var info = new FileInfo(tempPath);
        if (!info.Exists || info.Length < minBytes)
        {
            throw new InvalidOperationException($"Downloaded file {Path.GetFileName(finalPath)} was smaller than expected ({info.Length} bytes).");
        }

        if (File.Exists(finalPath))
        {
            File.Delete(finalPath);
        }

        File.Move(tempPath, finalPath);
    }

    private static void CleanupTempFiles(params string[] paths)
    {
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }
}
