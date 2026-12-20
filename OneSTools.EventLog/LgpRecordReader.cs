using System;
using System.IO;
using System.Text;
using System.Threading;

namespace OneSTools.EventLog
{
    // Framing is byte-oriented. UTF-8 continuation bytes cannot be delimiters.
    // Keep only a window while locating the end, even across a live append.
    internal sealed class LgpRecordReader
    {
        private const int MaxBytes = 16 * 1024 * 1024;
        internal const int MaxDepth = 64;
        internal const int MaxFields = 65536;
        private readonly FileStream _stream;
        private readonly byte[] _buffer = new byte[64 * 1024];
        private long _bufferStart;
        private int _index;
        private int _count;
        private long _depth;
        private long _fields;
        private bool _tooDeep;
        private bool _quoted;
        private int _quotedDateDigits = -1;
        private int _quotedSeparators;
        private bool _quotedRecordStart;
        private bool _complete;
        private bool _header;
        private int _prefixLength;
        private readonly byte[] _prefix = new byte[128];
        private readonly byte[] _timestamp = new byte[16];
        private int _timestampLength;
        private bool _trailingSpace;

        internal long Position => _bufferStart + _index;
        internal long Start { get; private set; }
        internal string Timestamp => _timestampLength == 14 ? Encoding.ASCII.GetString(_timestamp, 0, 14) :
            _timestampLength == 16 && _timestamp[0] == '"' && _timestamp[15] == '"'
                ? Encoding.ASCII.GetString(_timestamp, 1, 14) : null;
        internal string Error => Position - Start > MaxBytes ? "RecordTooLarge" :
            _tooDeep ? "NestingTooDeep" : _fields > MaxFields ? "TooManyFields" : null;

        internal LgpRecordReader(FileStream stream, long position)
        {
            _stream = stream;
            long length = stream.Length;
            if (position < 0 || position > length + 1)
                throw new InvalidDataException("Invalid LGP checkpoint.");

            // Older readers counted one lookahead byte, even at EOF. That byte
            // may now be the opening brace of a record appended without a comma.
            position = Math.Min(position, length);
            if (position > 1)
            {
                stream.Position = position - 2;
                if (stream.ReadByte() == '}' && stream.ReadByte() == '{')
                    position--;
            }
            _header = position == 0;
            _bufferStart = stream.Position = position;
        }

        private bool Fill(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            long start = Position;
            int count = _stream.Read(_buffer, 0, _buffer.Length);
            if (count == 0)
            {
                if (_stream.Length < start) throw new EndOfStreamException("LGP was truncated.");
                return false;
            }
            _bufferStart = start;
            _index = 0;
            _count = count;
            return true;
        }

        private InvalidDataException UnknownBoundary() =>
            new InvalidDataException($"Unknown LGP boundary at byte {Position}.");

        private void CheckPrefix()
        {
            string line = Encoding.UTF8.GetString(_prefix, 0, _prefixLength).TrimStart('\uFEFF').Trim();
            bool version = (line.StartsWith("1CV8LOG(ver ", StringComparison.Ordinal) ||
                            line.StartsWith("1CV8LOGT(ver ", StringComparison.Ordinal)) &&
                           line.EndsWith(")", StringComparison.Ordinal);
            if (line.Length != 0 && !version && !Guid.TryParseExact(line, "D", out _))
                throw UnknownBoundary();
            _prefixLength = 0;
        }

        private bool FindStart(CancellationToken token)
        {
            while (_index < _count || Fill(token))
            {
                byte b = _buffer[_index];
                if (b == '{' || b == '\r' || b == '\n' || b == ',')
                {
                    if (_prefixLength > 0) CheckPrefix();
                    if (b == '{')
                    {
                        _header = false;
                        _fields = 0;
                        _timestampLength = 0;
                        _trailingSpace = false;
                        _tooDeep = false;
                        _quotedDateDigits = -1;
                        _quotedSeparators = 0;
                        _quotedRecordStart = false;
                        Start = Position;
                        return true;
                    }
                }
                else if (_prefixLength > 0 || (b != ' ' && b != '\t'))
                {
                    if (!_header || _prefixLength == _prefix.Length) throw UnknownBoundary();
                    _prefix[_prefixLength++] = b;
                }
                _index++;
            }
            if (_prefixLength != 0) throw new EventLogReaderTimeoutException();
            return false;
        }

        private static bool Space(byte b) => b == ' ' || b == '\t' || b == '\r' || b == '\n';

        // Keep only the first token, even if the surrounding padding spans
        // multiple buffers or exceeds the record limit by itself.
        private void CaptureTimestamp(byte b)
        {
            if (Space(b)) _trailingSpace = _timestampLength > 0;
            else if (_trailingSpace || _timestampLength == _timestamp.Length) _timestampLength = -1;
            else _timestamp[_timestampLength++] = b;
        }

        // A date or a partial header can be literal comment text. In a following
        // LGP record the quote opening the comment comes after at least nine
        // field separators. The timestamp itself can also be quoted.
        private void CheckQuotedHeader(byte b)
        {
            if (_quotedRecordStart) return;
            if (_quotedSeparators > 0)
            {
                if (b == '"') _quotedSeparators = 0;
                else if (b == ',' && ++_quotedSeparators == 9) _quotedRecordStart = true;
            }
            else if (_quoted && b == '{') _quotedDateDigits = 0;
            else if (_quotedDateDigits >= 0)
            {
                if (b >= '0' && b <= '9' && _quotedDateDigits < 14) _quotedDateDigits++;
                else if (_quotedDateDigits == 14 && b == ',')
                {
                    _quotedSeparators = 1;
                    _quotedDateDigits = -1;
                }
                else if ((_quotedDateDigits != 0 && _quotedDateDigits != 14) || (!Space(b) && b != '"'))
                    _quotedDateDigits = -1;
            }
        }

        internal bool Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_complete) return true;
            if (_depth == 0 && !FindStart(token)) return false;

            while (_index < _count || Fill(token))
            {
                byte b = _buffer[_index++];
                if (_fields == 1 && _timestampLength >= 0 && (_quoted || b != ',' && b != '}'))
                    CaptureTimestamp(b);
                if (_quoted || _quotedDateDigits >= 0) CheckQuotedHeader(b);
                // In 1C a doubled quote toggles twice, even across buffer boundaries.
                if (b == '"') _quoted = !_quoted;
                else if (!_quoted)
                {
                    if (b == '{')
                    {
                        _fields++;
                        if (++_depth > MaxDepth) _tooDeep = true;
                    }
                    else if (b == ',') _fields++;
                    else if (b == '}' && --_depth == 0)
                    {
                        _complete = true;
                        return true;
                    }
                }
            }
            throw new EventLogReaderTimeoutException();
        }

        // A missing quote can make a brace inside the following comment
        // appear to end the damaged record. Check the suffix without consuming it.
        internal void ConfirmBoundary(CancellationToken token)
        {
            bool AtNextRecord(int b)
            {
                if (b == -1 && _quotedRecordStart) throw new EventLogReaderTimeoutException();
                if (b == -1 || b == '{' && !_quotedRecordStart) return true;
                if (b == ',' || b == ' ' || b == '\t' || b == '\r' || b == '\n') return false;
                throw UnknownBoundary();
            }

            for (int i = _index; i < _count; i++)
                if (AtNextRecord(_buffer[i])) return;

            long saved = _stream.Position;
            try
            {
                while (!AtNextRecord(_stream.ReadByte()))
                    token.ThrowIfCancellationRequested();
            }
            finally
            {
                _stream.Position = saved;
            }
        }

        // Do not advance to another frame if reference resolution or I/O failed.
        internal void Advance() => _complete = false;

        internal ReadOnlySpan<byte> Content(CancellationToken token)
        {
            if (Error != null) throw new InvalidOperationException("LGP record exceeds parser limits.");
            int count = (int)(Position - Start);
            if (Start >= _bufferStart)
                return _buffer.AsSpan((int)(Start - _bufferStart), count);

            // Only records spanning windows require a second read.
            var result = new byte[count];
            try
            {
                _stream.Position = Start;
                for (int offset = 0; offset < count;)
                {
                    token.ThrowIfCancellationRequested();
                    int read = _stream.Read(result, offset, Math.Min(_buffer.Length, count - offset));
                    if (read == 0) throw new EndOfStreamException("LGP changed during reading.");
                    offset += read;
                }
                return result;
            }
            finally
            {
                _stream.Position = _bufferStart + _count;
            }
        }
    }
}
