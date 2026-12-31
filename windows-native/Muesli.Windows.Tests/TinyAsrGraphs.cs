using System.Runtime.InteropServices;
using System.Text;

namespace Muesli.Windows.Tests;

/// <summary>
/// Writes complete TinyASR model folders with graphs of a few hundred bytes, in both export formats, so the
/// recognizer is tested against real ONNX sessions without the weights. The decoder is a lookup table: a
/// stateless one looks up its last token, a recurrent one counts the tokens in its state. Either way the
/// model says "Hello." once and then only blanks, but only if the recognizer feeds it correctly.
/// </summary>
internal static class TinyAsrGraphs
{
    // 12 is the end marker, which borrows the ID of a quotation mark.
    private static readonly string[] Tokens =
        ["<blk>", "<sos/eos>", "<unk>", "\u2581", "\u2581Hel", "lo", "-", "'", "(", ")", "&", "%", "\"", ".", "<reserved14>", "x"];

    private static readonly int[] Spoken = [4, 5, 13, 12];

    /// <summary>A sherpa-onnx export: one language, described in the metadata, and durations behind the token scores.</summary>
    public static void WriteSingleLanguage(string folder, string language, bool recurrent, int durations, int? declaredDurations = null)
    {
        var size = Tokens.Length + durations;
        File.WriteAllLines(Path.Combine(folder, "tokens.txt"), Tokens.Select((token, id) => $"{(id == 13 ? "<dup:xx:.>" : token)} {id}"));
        new Graph()
            .Input("x", Float, 0, 0, 80).Input("x_lens", Int64, 0)
            .Constant("weights", [80, 4], new float[320])
            .Node("MatMul", ["x", "weights"], ["encoder_out"]).Node("Identity", ["x_lens"], ["encoder_out_lens"])
            // The real exports do not declare the last size either.
            .Output("encoder_out", Float, 0, 0, 0).Output("encoder_out_lens", Int64, 0)
            .Metadata("model_type", "tiny_asr").Metadata("language", language)
            .Save(Path.Combine(folder, "encoder.int8.onnx"));

        var decoder = Table(new Graph().Input("y", Int64, 0, 2), recurrent, size, durations);
        if (recurrent)
        {
            decoder.Input("state", Float, 0, 2, 3)
                .Node("Gather", ["state", "zero"], ["layer"], axis: 1).Node("Gather", ["layer", "zero"], ["count"], axis: 1)
                .Node("Add", ["state", "one"], ["next_state"]).Output("next_state", Float, 0, 2, 3);
        }
        else
        {
            decoder.Node("Gather", ["y", "last"], ["row"], axis: 1);
        }

        decoder.Save(Path.Combine(folder, recurrent ? "decoder.onnx" : "decoder.int8.onnx"));
        new Graph()
            .Input("encoder_out", Float, 0, 4).Input("decoder_out", Float, 0, size)
            .Node("Identity", ["decoder_out"], ["logits"]).Output("logits", Float, 0, size)
            .Metadata("num_durations", $"{declaredDurations ?? durations}")
            .Save(Path.Combine(folder, "joiner.int8.onnx"));
    }

    /// <summary>The community export: a configuration file, the language as an input, and durations as an output of their own.</summary>
    public static void WriteMultilingual(string folder, bool recurrent, int durations)
    {
        var size = Tokens.Length + durations;
        File.WriteAllText(Path.Combine(folder, "tokens.json"), JsonSerializer.Serialize(Tokens));
        File.WriteAllText(Path.Combine(folder, "config.json"), $$"""
            {"model_type":"tinyasr","max_audio_samples":640000,"language_slots":{"ru":0,"uk":1},
             "shared_vocab_size":14,"language_vocab_size":1,"context_size":2,"decoder_hidden_size":{{(recurrent ? 3 : 0)}},
             "blank_idx":0,"eou_idx":12,"subsampling_factor":4,"max_tokens_per_step":3,
             "first_block_all":false,"language_characters":{} }
            """);
        new Graph()
            .Input("features", Float, 0, 0, 80).Input("features_lens", Int64, 0).Input("language_id", Int64, 0)
            .Constant("weights", [80, 4], new float[320])
            .Node("MatMul", ["features", "weights"], ["encoder_out"]).Node("Identity", ["features_lens"], ["encoder_out_lens"])
            .Output("encoder_out", Float, 0, 0, 4).Output("encoder_out_lens", Int64, 0)
            .Save(Path.Combine(folder, "encoder.int8.onnx"));

        var decoder = Table(new Graph().Input("tokens", Int64, 0, 2), recurrent, size, durations);
        if (recurrent)
        {
            decoder.Input("h", Float, 1, 0, 3).Input("c", Float, 1, 0, 3)
                .Node("Gather", ["h", "zero"], ["layer"], axis: 0).Node("Gather", ["layer", "zero"], ["count"], axis: 1)
                .Node("Add", ["h", "one"], ["h_out"]).Node("Identity", ["c"], ["c_out"])
                .Output("h_out", Float, 1, 0, 3).Output("c_out", Float, 1, 0, 3);
        }
        else
        {
            decoder.Node("Gather", ["tokens", "last"], ["row"], axis: 1);
        }

        decoder.Save(Path.Combine(folder, "decoder.int8.onnx"));
        var joiner = new Graph()
            .Input("encoder_out", Float, 0, 4).Input("decoder_out", Float, 0, size)
            .Constant("tokens", [Tokens.Length], [.. Enumerable.Range(0, Tokens.Length).Select(id => (long)id)])
            .Node("Gather", ["decoder_out", "tokens"], ["logits"], axis: 1).Output("logits", Float, 0, Tokens.Length);
        if (durations > 0)
        {
            joiner.Constant("rest", [durations], [.. Enumerable.Range(Tokens.Length, durations).Select(id => (long)id)])
                .Node("Gather", ["decoder_out", "rest"], ["durations"], axis: 1).Output("durations", Float, 0, durations);
        }

        joiner.Save(Path.Combine(folder, "joiner.int8.onnx"));
    }

    /// <summary>The scores for the next token: one row for each token already said, or for each possible last token.</summary>
    private static Graph Table(Graph decoder, bool recurrent, int size, int durations)
    {
        var rows = new float[Tokens.Length * size];
        for (var row = 0; row < Tokens.Length; row++)
        {
            var said = recurrent ? row : Array.IndexOf(Spoken, row) + 1;
            rows[row * size + (said < Spoken.Length ? Spoken[said] : 0)] = 9;
            // Two frames for every step. Ignoring the durations would change the times.
            if (durations > 0) rows[row * size + Tokens.Length + 2] = 9;
        }

        decoder.Constant("table", [Tokens.Length, size], rows).Constant("zero", [], [0L]).Constant("last", [], [1L]).Constant("one", [], [1f]);
        if (recurrent) decoder.Late("Cast", ["count"], ["row"], to: Int64);
        return decoder.Late("Gather", ["table", "row"], ["decoder_out"], axis: 0).Output("decoder_out", Float, 0, size);
    }

    private const int Float = 1;
    private const int Int64 = 7;

    /// <summary>Just enough of the ONNX file format (protocol buffers) for the graphs above.</summary>
    private sealed class Graph
    {
        private readonly MemoryStream _graph = new();
        private readonly MemoryStream _late = new();
        private readonly MemoryStream _metadata = new();

        /// <summary>A size of 0 is left open.</summary>
        public Graph Input(string name, int type, params int[] shape) => Value(11, name, type, shape);
        public Graph Output(string name, int type, params int[] shape) => Value(12, name, type, shape);

        public Graph Constant(string name, int[] shape, float[] values) => Constant(name, Float, shape, MemoryMarshal.AsBytes(values.AsSpan()));
        public Graph Constant(string name, int[] shape, long[] values) => Constant(name, Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()));

        public Graph Node(string operation, string[] inputs, string[] outputs, int? axis = null, int? to = null)
        {
            Bytes(_graph, 1, NodeBytes(operation, inputs, outputs, axis, to));
            return this;
        }

        /// <summary>A node that uses results of nodes added after it, so it is written last.</summary>
        public Graph Late(string operation, string[] inputs, string[] outputs, int? axis = null, int? to = null)
        {
            Bytes(_late, 1, NodeBytes(operation, inputs, outputs, axis, to));
            return this;
        }

        public Graph Metadata(string key, string value)
        {
            Bytes(_metadata, 14, Message(entry => { Text(entry, 1, key); Text(entry, 2, value); }));
            return this;
        }

        public void Save(string path)
        {
            _late.WriteTo(_graph);
            Text(_graph, 2, "test");
            File.WriteAllBytes(path, Message(model =>
            {
                Number(model, 1, 8);
                Bytes(model, 7, _graph.ToArray());
                Bytes(model, 8, Message(opset => { Text(opset, 1, ""); Number(opset, 2, 17); }));
                _metadata.WriteTo(model);
            }));
        }

        private static byte[] NodeBytes(string operation, string[] inputs, string[] outputs, int? axis, int? to) => Message(node =>
        {
            foreach (var input in inputs) Text(node, 1, input);
            foreach (var output in outputs) Text(node, 2, output);
            Text(node, 4, operation);
            if ((axis ?? to) is { } value)
                Bytes(node, 5, Message(attribute => { Text(attribute, 1, axis is null ? "to" : "axis"); Number(attribute, 3, value); Number(attribute, 20, 2); }));
        });

        private Graph Value(int field, string name, int type, int[] shape)
        {
            Bytes(_graph, field, Message(value =>
            {
                Text(value, 1, name);
                Bytes(value, 2, Message(kind => Bytes(kind, 1, Message(tensor =>
                {
                    Number(tensor, 1, type);
                    Bytes(tensor, 2, Message(dimensions =>
                    {
                        for (var index = 0; index < shape.Length; index++)
                        {
                            var (size, open) = (shape[index], $"{name}_{index}");
                            Bytes(dimensions, 1, Message(dimension => { if (size > 0) Number(dimension, 1, size); else Text(dimension, 2, open); }));
                        }
                    }));
                }))));
            }));
            return this;
        }

        private Graph Constant(string name, int type, int[] shape, ReadOnlySpan<byte> values)
        {
            var data = values.ToArray();
            Bytes(_graph, 5, Message(tensor =>
            {
                foreach (var size in shape) Number(tensor, 1, size);
                Number(tensor, 2, type);
                Text(tensor, 8, name);
                Bytes(tensor, 9, data);
            }));
            return this;
        }

        private static byte[] Message(Action<MemoryStream> write)
        {
            var stream = new MemoryStream();
            write(stream);
            return stream.ToArray();
        }

        private static void Text(MemoryStream stream, int field, string value) => Bytes(stream, field, Encoding.UTF8.GetBytes(value));

        private static void Bytes(MemoryStream stream, int field, byte[] value)
        {
            Varint(stream, field << 3 | 2);
            Varint(stream, value.Length);
            stream.Write(value);
        }

        private static void Number(MemoryStream stream, int field, long value)
        {
            Varint(stream, field << 3);
            Varint(stream, value);
        }

        private static void Varint(MemoryStream stream, long value)
        {
            for (; value > 127; value >>= 7) stream.WriteByte((byte)(value | 128));
            stream.WriteByte((byte)value);
        }
    }
}
