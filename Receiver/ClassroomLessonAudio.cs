using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Avalonia.Threading;
using ICeClass.VideoBooth.Transport;

namespace ICeClass.Receiver;

/// <summary>Opt-in local transcription for the current video booth sheet.</summary>
internal sealed class ClassroomLessonAudio : IDisposable
{
    private readonly Func<bool> _otherAudioBusy;
    private readonly Func<bool> _modelsReady;
    private readonly DispatcherTimer _timer;
    private LessonAudioState _requested;
    private Episode? _episode;
    private Recording? _recording, _finishing;
    private SelfStudyAudio? _microphone;
    private long _retryAfter, _lastPhoneBlock;
    private bool _disposed;

    internal ClassroomLessonAudio(Func<bool> otherAudioBusy, Func<bool>? modelsReady = null)
    {
        _otherAudioBusy = otherAudioBusy;
        _modelsReady = modelsReady ?? (() => VoiceResourceFiles.Resources.RecognitionReady);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => UpdateInput();
    }

    internal Action<long, string, string>? Changed;
    private string? _notice;
    private void Report(string state, string message = "")
    {
        var key = $"{_requested.Epoch}:{state}:{message}";
        if (key == _notice) return;
        _notice = key;
        Changed?.Invoke(_requested.Epoch, state, message);
    }

    internal LessonAudioSource RequestedSource => _requested.Source;
    internal bool HasInput => _recording is not null;

    internal void SetState(LessonAudioState state)
    {
        if (_disposed || state.Epoch < _requested.Epoch || state == _requested) return;
        if (state.Epoch != _requested.Epoch || state.Source is LessonAudioSource.Reset or LessonAudioSource.Off) Reset();
        if (state.Source is LessonAudioSource.Phone or LessonAudioSource.Local) _episode ??= new();
        StopInput(flush: true);
        _requested = state;
        _lastPhoneBlock = 0;
        _retryAfter = 0;
        if (state.Source is LessonAudioSource.Local or LessonAudioSource.Phone) _timer.Start();
        else { _timer.Stop(); Report("paused"); }
        UpdateInput();
    }

    private void UpdateInput()
    {
        var episode = _episode;
        if (_disposed || episode is null || _requested.Source is not (LessonAudioSource.Local or LessonAudioSource.Phone)) return;
        if (episode.Full || _otherAudioBusy() || !_modelsReady())
        {
            StopInput(flush: true);
            Report("unavailable", episode.Full ? "本题已收音 5 分钟" : !_modelsReady() ? "本机未准备好语音资源，仅点评画面" : "语音正在使用，已暂停收音");
            return;
        }
        if (_recording is not null)
        {
            if (episode.Truncated) Report("partial", "部分讲解未识别，仍可点评画面");
            else if (_requested.Source == LessonAudioSource.Phone && (_lastPhoneBlock == 0 || Now() - _lastPhoneBlock > 1500))
                Report("waiting", "等待手机声音");
            else Report("recording");
            return;
        }
        if (Environment.TickCount64 < _retryAfter) return;
        var recording = _recording = new(episode, _requested.Frozen, _finishing?.Finished, failed => Dispatcher.UIThread.Post(() => InputFailed(failed)));
        if (_requested.Source == LessonAudioSource.Phone) return;
        try
        {
            _microphone = new SelfStudyAudio(_ => { }, () => { },
                () => Dispatcher.UIThread.Post(() => InputFailed(recording)), () => { },
                captureOnly: (samples, endedAt) =>
                    recording.Add(samples, Now() - Math.Max(0, Environment.TickCount64 - endedAt)));
            _microphone.Start();
        }
        catch (Exception error) when (error is not OutOfMemoryException) { InputFailed(recording); }
    }

    private void InputFailed(Recording recording)
    {
        if (!ReferenceEquals(_recording, recording)) return;
        StopInput(flush: false);
        Report("unavailable", "本机收音异常，仍可点评画面");
        _retryAfter = Environment.TickCount64 + 8000;
    }

    internal void Receive(LessonAudioPcm block)
    {
        if (_requested.Source != LessonAudioSource.Phone || block.Epoch != _requested.Epoch ||
            _recording is not { } recording || _otherAudioBusy()) return;
        var now = Now();
        if (block.EndedAt - 250 < block.Epoch || block.EndedAt < now - 1500 || block.EndedAt > now + 100 ||
            block.EndedAt - _lastPhoneBlock < 180) return;
        _lastPhoneBlock = block.EndedAt;
        var pcm = Convert.FromBase64String(block.Pcm);
        var samples = new float[pcm.Length / 2];
        for (var index = 0; index < samples.Length; index++)
            samples[index] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(index * 2)) / 32768f;
        recording.Add(samples, block.EndedAt);
    }

    private void StopInput(bool flush)
    {
        var recording = _recording;
        _recording = null;
        if (!flush) { _finishing?.End(false); _finishing = null; }
        if (recording is not null)
        {
            recording.End(flush);
            if (flush) _finishing = recording;
        }
        var microphone = _microphone;
        _microphone = null;
        try { microphone?.Dispose(); }
        catch (Exception error) when (error is not OutOfMemoryException) { /* USB or Windows may already have stopped it. */ }
    }

    internal async Task<ClassroomMathTranscript[]> SnapshotAsync(long epoch, long startAt, long answerAt, CancellationToken token)
    {
        if (epoch != _requested.Epoch || _episode is not { } episode) return [];
        if (_requested.Source is LessonAudioSource.Local or LessonAudioSource.Phone) SetState(new(epoch, LessonAudioSource.Hold));
        if (_finishing is { } finishing)
        {
            try { await finishing.Finished.WaitAsync(TimeSpan.FromMilliseconds(2500), token); }
            catch (TimeoutException) { }
        }
        if (!ReferenceEquals(episode, _episode)) return [];
        return episode.Read(startAt, answerAt);
    }

    internal async Task<ClassroomMathSpeech?> SpeechAsync(long epoch, CancellationToken token)
    {
        if (epoch != _requested.Epoch || _episode is not { } episode) return null;
        if (_requested.Source is LessonAudioSource.Local or LessonAudioSource.Phone) SetState(new(epoch, LessonAudioSource.Hold));
        if (_finishing is { } finishing)
        {
            try { await finishing.Finished.WaitAsync(TimeSpan.FromMilliseconds(2500), token); }
            catch (TimeoutException) { episode.Truncated = true; }
        }
        return ReferenceEquals(_episode, episode) ? episode.Speech() : null;
    }

    internal void Reset()
    {
        _timer.Stop();
        StopInput(flush: false);
        _episode?.Clear();
        _episode = null;
        _requested = new(_requested.Epoch, LessonAudioSource.Off);
    }

    public void Dispose() { _disposed = true; Reset(); }
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal sealed class Episode
    {
        private const int EarlyToleranceMs = 2000, LateToleranceMs = 1500;
        private readonly List<(long StartAt, long EndAt, ClassroomMathTranscript Segment)> _segments = [];
        private bool _ended;
        internal volatile bool Truncated;
        private int _duration;
        internal bool Full => Volatile.Read(ref _duration) >= 300000;
        internal int Advance(int milliseconds) => Interlocked.Add(ref _duration, milliseconds);
        internal void Add(long start, long end, string text, int offset = 0, bool frozen = false)
        {
            text = text.Trim();
            if (text.Length == 0) return;
            // Collapse whitespace so escaped line breaks cannot inflate the model request.
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.EnumerateRunes().Count() > 240) { text = string.Concat(text.EnumerateRunes().Take(240)); Truncated = true; }
            lock (_segments)
            {
                if (_ended) return;
                _segments.Add((start, end, new(offset, text, frozen)));
                while (_segments.Count > 24 || _segments.Sum(item => item.Segment.Text.EnumerateRunes().Count()) > 1200)
                    { _segments.RemoveAt(0); Truncated = true; }
            }
        }
        internal ClassroomMathSpeech? Speech()
        {
            lock (_segments)
            {
                if (_ended || _segments.Count == 0) return null;
                var duration = Math.Min(_duration, 300000);
                var previous = -1;
                var parts = new List<ClassroomMathTranscript>();
                foreach (var (_, _, segment) in _segments)
                {
                    var offset = Math.Max(previous + 1, segment.OffsetMs);
                    if (offset > duration) break;
                    parts.Add(segment with { OffsetMs = offset });
                    previous = offset;
                }
                return parts.Count == 0 ? null : new(duration, parts.ToArray(), Truncated);
            }
        }
        internal ClassroomMathTranscript[] Read(long start, long end)
        {
            lock (_segments)
            {
                Trim(end);
                var duration = end - start;
                var previous = -1L;
                var result = new List<ClassroomMathTranscript>(_segments.Count);
                foreach (var item in _segments.Where(item => item.EndAt >= start && item.StartAt >= start - EarlyToleranceMs &&
                    item.StartAt <= end + LateToleranceMs && item.EndAt <= end + LateToleranceMs)
                    .OrderBy(item => item.StartAt).DistinctBy(item => item.StartAt))
                {
                    var offset = Math.Max(previous + 1, Math.Clamp(item.StartAt - start, 0, duration));
                    if (offset > duration) break;
                    result.Add(item.Segment with { OffsetMs = (int)offset });
                    previous = offset;
                }
                return result.ToArray();
            }
        }
        private void Trim(long now) => _segments.RemoveAll(item => item.StartAt < now - WritingProcess.WindowMs);
        internal void Clear() { lock (_segments) { _ended = true; _segments.Clear(); } }
    }

    private sealed class Recording
    {
        private readonly Channel<(float[] Samples, long End)> _frames = Channel.CreateBounded<(float[], long)>(24);
        private int _discard;
        internal Task Finished { get; }
        private readonly Episode _episode;
        internal Recording(Episode episode, bool frozen, Task? previous, Action<Recording> failed)
        {
            _episode = episode;
            Finished = Task.Run(async () =>
            {
                if (previous is not null) await previous;
                if (Volatile.Read(ref _discard) == 0) await Run(episode, frozen, failed);
            });
        }
        internal void Add(float[] samples, long end)
        {
            if (!_frames.Writer.TryWrite((samples, end))) _episode.Truncated = true;
        }
        internal void End(bool flush)
        {
            if (!flush) Volatile.Write(ref _discard, 1);
            _frames.Writer.TryComplete();
        }

        private async Task Run(Episode episode, bool frozen, Action<Recording> failed)
        {
            SenseVoiceRecognizer? recognizer = null;
            var elapsed = 0;
            try
            {
                using var segmenter = new BanbanSpeechSegmenter(8 * 16000, continuous: true);
                long last = 0;
                await foreach (var frame in _frames.Reader.ReadAllAsync())
                {
                    if (Volatile.Read(ref _discard) != 0) break;
                    var gap = frame.End - last - frame.Samples.Length / 16;
                    if (last != 0 && gap is > 180 or < -180) segmenter.Reset();
                    if (episode.Full) break;
                    elapsed = episode.Advance(frame.Samples.Length / 16);
                    if (elapsed > 300000) { episode.Truncated = true; break; }
                    last = frame.End;
                    Decode(segmenter.Accept(frame.Samples), last);
                }
                if (Volatile.Read(ref _discard) == 0) Decode(segmenter.Flush(), last);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { failed(this); }
            finally
            {
                recognizer?.Dispose();
                while (_frames.Reader.TryRead(out _)) { }
            }

            void Decode(BanbanSpeechAudio? audio, long end)
            {
                if (audio is not { SpeechSamples: >= 2400 } segment || Volatile.Read(ref _discard) != 0) return;
                recognizer ??= new SenseVoiceRecognizer(BanbanVoiceModels.Resolve("ICeClass.Voice.Asr.", "sensevoice-small-int8-2365baea"));
                var text = recognizer.Recognize(segment.Samples);
                if (Volatile.Read(ref _discard) == 0) episode.Add(end - segment.CapturedSamples / 16, end, text, Math.Max(0, elapsed - segment.CapturedSamples / 16), frozen);
            }
        }
    }
}
