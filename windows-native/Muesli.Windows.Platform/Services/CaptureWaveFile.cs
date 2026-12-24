using System.Text;
using NAudio.Wave;

namespace Muesli.Windows.Services;

internal sealed class CaptureWaveFile : IDisposable
{
    private const int RiffHeaderBytes = 12;
    private const int ChunkHeaderBytes = 8;
    private readonly object _gate = new();
    private readonly string _path;
    private readonly Action<Exception> _writeFailed;
    private WaveFileWriter? _writer;
    private bool _failureReported;

    public CaptureWaveFile(string path, WaveFormat format, Action<Exception> writeFailed, Stream? stream = null)
    {
        _path = path;
        _writeFailed = writeFailed;
        _writer = new WaveFileWriter(stream ?? new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), format);
    }

    public void Write(byte[] buffer, int count)
    {
        Exception? failure = null;
        lock (_gate)
        {
            try
            {
                _writer?.Write(buffer, 0, count);
            }
            catch (IOException exception)
            {
                failure = FirstFailure(exception);
                Close();
            }
        }

        if (failure is not null) _writeFailed(failure);
    }

    public void Dispose()
    {
        Exception? failure;
        lock (_gate) failure = Close();
        if (failure is not null) _writeFailed(failure);
    }

    private Exception? Close()
    {
        var writer = _writer;
        _writer = null;
        try
        {
            writer?.Dispose();
            return null;
        }
        catch (IOException exception)
        {
            var failure = FirstFailure(exception);
            TryDescribeWrittenAudio(_path);
            return failure;
        }
    }

    private Exception? FirstFailure(Exception exception)
    {
        if (_failureReported) return null;
        _failureReported = true;
        return exception;
    }

    internal static void TryDescribeWrittenAudio(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var reader = new BinaryReader(file, Encoding.ASCII, leaveOpen: true);
            using var writer = new BinaryWriter(file, Encoding.ASCII, leaveOpen: true);
            file.Position = 4;
            writer.Write((uint)(file.Length - ChunkHeaderBytes));
            for (long chunk = RiffHeaderBytes; chunk + ChunkHeaderBytes <= file.Length;)
            {
                file.Position = chunk;
                var name = Encoding.ASCII.GetString(reader.ReadBytes(4));
                var size = reader.ReadUInt32();
                if (name == "data")
                {
                    file.Position = chunk + 4;
                    writer.Write((uint)(file.Length - chunk - ChunkHeaderBytes));
                    return;
                }

                chunk += ChunkHeaderBytes + size;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
