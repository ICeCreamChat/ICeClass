using System.Runtime.InteropServices;
using SherpaOnnx;

namespace ICeClass.Receiver;

/// <summary>Shared local utterance recognition for Banban and teacher voice messages.</summary>
internal sealed class SenseVoiceRecognizer : IDisposable
{
    private sealed class Model(OfflineRecognizer recognizer)
    {
        internal readonly OfflineRecognizer Recognizer = recognizer;
        internal int References;
    }
    private static readonly Dictionary<(string Folder, string Language, bool Itn), Model> Models = new();
    private readonly (string Folder, string Language, bool Itn) _key;
    private readonly Model _model;
    private bool _disposed;

    // Sherpa's managed configuration marshals paths with the process ANSI code page.
    // The native library interprets those bytes as UTF-8.
    internal static bool CanOpenModelPath(string path) => path.All(char.IsAscii) || GetACP() == 65001;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetACP();

    internal SenseVoiceRecognizer(string modelFolder, string language = "auto", bool useInverseTextNormalization = true)
    {
        if (!CanOpenModelPath(modelFolder))
            throw new NotSupportedException("当前 Windows 无法从此路径打开离线模型。请使用只含英文字母和数字的路径，或更新 Windows。");
        _key = (modelFolder, language, useInverseTextNormalization);
        lock (Models)
        {
            if (!Models.TryGetValue(_key, out var model))
                Models.Add(_key, model = new(Create(modelFolder, language, useInverseTextNormalization)));
            _model = model;
            _model.References++;
        }
    }

    private static OfflineRecognizer Create(string modelFolder, string language, bool useInverseTextNormalization)
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.SenseVoice.Model = Path.Combine(modelFolder, "model.int8.onnx");
        config.ModelConfig.SenseVoice.Language = language;
        config.ModelConfig.SenseVoice.UseInverseTextNormalization = useInverseTextNormalization ? 1 : 0;
        config.ModelConfig.Tokens = Path.Combine(modelFolder, "tokens.txt");
        config.ModelConfig.NumThreads = Math.Min(2, Environment.ProcessorCount);
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";
        return new OfflineRecognizer(config);
    }

    internal string Recognize(float[] samples) => Recognize(samples, withoutItn: false);

    internal string Recognize(float[] samples, bool withoutItn)
    {
        lock (_model) return Decode(samples, withoutItn);
    }

    internal string TryRecognize(float[] samples)
    {
        if (!Monitor.TryEnter(_model)) return "";
        try { return Decode(samples, false); }
        finally { Monitor.Exit(_model); }
    }

    private string Decode(float[] samples, bool withoutItn)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.Length == 0) return "";
        using var stream = _model.Recognizer.CreateStream();
        if (withoutItn) stream.SetOption("use_itn", "0");
        stream.AcceptWaveform(16000, samples);
        _model.Recognizer.Decode(stream);
        return stream.Result.Text.Trim();
    }

    public void Dispose()
    {
        lock (Models)
        lock (_model)
        {
            if (_disposed) return;
            _disposed = true;
            if (--_model.References != 0) return;
            Models.Remove(_key);
            _model.Recognizer.Dispose();
        }
    }
}
