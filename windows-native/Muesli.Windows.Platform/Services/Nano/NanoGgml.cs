using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;

namespace Muesli.Windows.Services;

/// <summary>CPU adapter for the specified Cohere Nano GGUF. One stream at a time.</summary>
internal sealed unsafe class NanoGgml : ICohereNanoRecognizer
{
    internal const string Sha256 = NanoModelPack.Digest;
    private readonly object _gate = new();
    private readonly string[] _vocab;
    private readonly Lazy<CohereWordAligner> _align;
    private MemoryMappedViewAccessor? _view;
    private bool _held;
    private nint _model;
    internal bool ReusedVerification { get; }
    internal double VerificationMs { get; }

    private static class Api
    {
        // Suppress beforefieldinit so the CPU check always precedes native loading.
        static Api() { }

        private static readonly nint Module = NanoRuntime.Module;
        private static nint Bind(string name) => NativeLibrary.GetExport(Module, name);
        internal static readonly delegate* unmanaged<byte*, nuint, int, nint> Open =
            (delegate* unmanaged<byte*, nuint, int, nint>)Bind("nano_open");
        internal static readonly delegate* unmanaged<nint, void> Close = (delegate* unmanaged<nint, void>)Bind("nano_close");
        internal static readonly delegate* unmanaged<nint, int, int, nint> Piece =
            (delegate* unmanaged<nint, int, int, nint>)Bind("nano_piece");
        internal static readonly delegate* unmanaged<nint, float*, int, int, int*, int, float*, int, double*, int> Run =
            (delegate* unmanaged<nint, float*, int, int, int*, int, float*, int, double*, int>)Bind("nano_run");
    }

    internal NanoGgml(string file, int threads)
    {
        if (!NanoRuntime.Available)
            throw new PlatformNotSupportedException("No compatible Windows x64 Nano runtime is installed.");
        if (threads is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(threads));
        var start = Stopwatch.GetTimestamp();
        using var input = NanoVerification.Open(file);
        ReusedVerification = NanoVerification.Verify(input, NanoVerification.DefaultReceipt);
        VerificationMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        try
        {
            using var map = MemoryMappedFile.CreateFromFile(input, null, 0, MemoryMappedFileAccess.Read,
                HandleInheritability.None, leaveOpen: true);
            _view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* data = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
            _held = true;
            _model = Api.Open(data, (nuint)input.Length, threads);
            if (_model == 0) throw new InvalidDataException("Cannot initialize the Nano graph.");
            _vocab = Table(0, 16384);
            _align = new(() => new CohereWordAligner(Table(1, 14964), Table(2, 23069)));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private string[] Table(int table, int count) =>
        Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUTF8(Api.Piece(_model, table, i))
            ?? throw new InvalidDataException("Missing GGUF vocabulary entry.")).ToArray();

    public CohereTranscript Transcribe(ReadOnlySpan<float> audio, string language, bool timed = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_model == 0, this);
            var lang = language.ToLowerInvariant();
            if (lang == "auto") lang = "unklang";
            if (lang is not ("ar" or "de" or "el" or "en" or "es" or "fr" or "it" or "ja" or "ko" or "nl" or "pl" or "pt" or "vi" or "zh" or "unklang"))
                throw new ArgumentException("Unsupported Nano prompt.", nameof(language));
            int prompt = Array.IndexOf(_vocab, $"<|{lang}|>");
            if (prompt < 0) throw new InvalidDataException("Missing prompt token.");
            var mel = NanoFeatures.Extract(audio, out int frames);
            if (frames < 10 || TensorPrimitives.MaxMagnitude<float>(mel) is < 1f and > -1f)
            {
                return new("", null);
            }

            int[] ids = new int[Math.Max(32, frames * 12 / 100)];
            float[]? scores = timed ? new float[((frames + 7) / 8) * 14965] : null;
            int count;
            double encoder;
            fixed (float* input = mel, logits = scores)
            fixed (int* tokens = ids)
                count = Api.Run(_model, input, frames, prompt, tokens, ids.Length, logits, scores?.Length ?? 0, &encoder);
            if ((uint)count > (uint)ids.Length) throw new InvalidDataException("Nano inference failed.");
            var emitted = ids.AsSpan(0, count).ToArray();
            string text = CohereTranscribe2Recognizer.DecodeText(_vocab, emitted);
            IReadOnlyList<TimedWord>? words = null;
            if (scores is not null && text.Length > 0)
            {
                var pieces = CohereTranscribe2Recognizer.SplitWords(_vocab, emitted,
                    CohereTranscribe2Recognizer.IsMostlyChineseOrJapanese(text));
                words = _align.Value.Align(pieces, scores, 14965);
            }
            return new(text, words);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_model != 0) Api.Close(_model);
            _model = 0;
            if (_held) _view!.SafeMemoryMappedViewHandle.ReleasePointer();
            _held = false;
            _view?.Dispose();
            _view = null;
            _view = null;
        }
    }
}
