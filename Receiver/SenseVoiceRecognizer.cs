using System.Runtime.InteropServices;
using SherpaOnnx;

namespace ICeClass.Receiver;

/// <summary>Shared local utterance recognition for Banban and teacher voice messages.</summary>
internal sealed class SenseVoiceRecognizer : IDisposable
{
    private readonly OfflineRecognizer _recognizer;

    // Sherpa's managed configuration marshals paths with the process ANSI code page.
    // The native library interprets those bytes as UTF-8.
    internal static bool CanOpenModelPath(string path) => path.All(char.IsAscii) || GetACP() == 65001;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetACP();

    internal SenseVoiceRecognizer(string modelFolder, string language = "auto", bool useInverseTextNormalization = true)
    {
        if (!CanOpenModelPath(modelFolder))
            throw new NotSupportedException("当前 Windows 无法从此路径打开离线模型。请使用只含英文字母和数字的路径，或更新 Windows。");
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
        _recognizer = new OfflineRecognizer(config);
    }

    internal string Recognize(float[] samples) => Recognize(samples, withoutItn: false);

    internal string Recognize(float[] samples, bool withoutItn)
    {
        if (samples.Length == 0) return "";
        using var stream = _recognizer.CreateStream();
        if (withoutItn) stream.SetOption("use_itn", "0");
        stream.AcceptWaveform(16000, samples);
        _recognizer.Decode(stream);
        return stream.Result.Text.Trim();
    }

    public void Dispose() => _recognizer.Dispose();
}
