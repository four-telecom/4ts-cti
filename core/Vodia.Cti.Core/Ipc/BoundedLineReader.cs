using System.Text;

namespace Vodia.Cti.Core.Ipc;

/// <summary>
/// Reads LF-terminated UTF-8 lines and enforces the length limit while reading – StreamReader.ReadLineAsync
/// would buffer an endless line completely before the caller could check its length.
/// </summary>
public sealed class BoundedLineReader
{
    private readonly Stream _stream;
    private readonly int _maxBytes;
    private readonly byte[] _buffer = new byte[4096];
    private readonly MemoryStream _line = new();
    private int _start;
    private int _end;

    public BoundedLineReader(Stream stream, int maxBytes)
    {
        _stream = stream;
        _maxBytes = maxBytes;
    }

    /// <returns>The next line without CR/LF, or null at end of stream.</returns>
    /// <exception cref="InvalidDataException">The line exceeds the limit.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        while (true)
        {
            var nl = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (nl >= 0)
            {
                Append(_start, nl - _start);
                _start = nl + 1;
                return Finish();
            }
            Append(_start, _end - _start);
            _start = _end = 0;
            var n = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
            if (n == 0) return _line.Length == 0 ? null : Finish();
            _end = n;
        }
    }

    private void Append(int offset, int count)
    {
        if (count <= 0) return;
        if (_line.Length + count > _maxBytes) throw new InvalidDataException($"IPC line longer than {_maxBytes} bytes");
        _line.Write(_buffer, offset, count);
    }

    private string Finish()
    {
        var bytes = _line.GetBuffer();
        var length = (int)_line.Length;
        if (length > 0 && bytes[length - 1] == (byte)'\r') length--;
        var text = Encoding.UTF8.GetString(bytes, 0, length);
        _line.SetLength(0);
        return text;
    }
}
