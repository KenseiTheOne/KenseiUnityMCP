using System;
using System.Text;

namespace Kensei.UnityMcp.Transport
{
    internal sealed class LineTooLongException : Exception
    {
        public LineTooLongException(int limit) : base($"line exceeds {limit} bytes") { }
    }

    /// <summary>
    /// Splits a byte stream into UTF-8 lines terminated by '\n' (a trailing '\r' is dropped).
    /// Works on bytes, so a multi-byte character split across reads is decoded correctly.
    /// </summary>
    internal sealed class LineFramer
    {
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, false);

        byte[] _buffer = new byte[8192];
        int _length;
        int _scanned; // bytes already known to contain no '\n'

        public LineFramer(int maxLineBytes) => MaxLineBytes = maxLineBytes;

        public int MaxLineBytes { get; set; }

        public ArraySegment<byte> Pending => new ArraySegment<byte>(_buffer, 0, _length);

        public void Append(byte[] data, int offset, int count)
        {
            if (_length + count > _buffer.Length)
            {
                var size = _buffer.Length;
                while (size < _length + count) size *= 2;
                Array.Resize(ref _buffer, size);
            }
            Buffer.BlockCopy(data, offset, _buffer, _length, count);
            _length += count;
        }

        /// <exception cref="LineTooLongException">The pending line is longer than <see cref="MaxLineBytes"/>.</exception>
        public bool TryReadLine(out string line)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _scanned, _length - _scanned);
            if (newline < 0)
            {
                _scanned = _length;
                if (_length > MaxLineBytes) throw new LineTooLongException(MaxLineBytes);
                line = null;
                return false;
            }
            if (newline > MaxLineBytes) throw new LineTooLongException(MaxLineBytes);

            var end = newline > 0 && _buffer[newline - 1] == (byte)'\r' ? newline - 1 : newline;
            line = Utf8.GetString(_buffer, 0, end);

            var rest = _length - newline - 1;
            Buffer.BlockCopy(_buffer, newline + 1, _buffer, 0, rest);
            _length = rest;
            _scanned = 0;
            return true;
        }
    }
}
