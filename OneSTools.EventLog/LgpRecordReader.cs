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
        internal const int RequiredFields = 17;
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
        private enum Field { Start, Bare, Quoted, ClosingQuote, End }
        private Field _field;
        private long _rootFields;
        private int _quotedDateDigits;
        private bool _quotedRecordStart;
        private bool _headerInField;
        private bool _ambiguous;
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
                        _quotedRecordStart = _headerInField = false;
                        _ambiguous = false;
                        _rootFields = 1;
                        _field = Field.Start;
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

        // A timestamp in a string is ordinary text unless the outer fields
        // break off early or a quote no longer delimits a complete value.
        // Track the timestamp across quotes since the date itself may be quoted.
        private void CheckQuotedHeader(byte b)
        {
            if (_headerInField) return;
            if (_field == Field.Quoted && b == '{') _quotedDateDigits = 0;
            else if (_quotedDateDigits >= 0)
            {
                if (b >= '0' && b <= '9' && _quotedDateDigits < 14) _quotedDateDigits++;
                else if (_quotedDateDigits == 14 && b == ',')
                {
                    _quotedRecordStart = _headerInField = true;
                    _quotedDateDigits = -1;
                    // Transaction and data are lists, never quoted scalars.
                    if (_depth == 1 && (_rootFields == 3 || _rootFields == 12)) _ambiguous = true;
                }
                else if ((_quotedDateDigits != 0 && _quotedDateDigits != 14) || (!Space(b) && b != '"'))
                    _quotedDateDigits = -1;
            }
        }

        // Only separators outside strings contribute to the record shape.
        // Defer the decision about a closing quote until the next byte, even
        // if a doubled quote is split across buffers or a live append.
        private bool IsDelimiter(byte b)
        {
            if (_field == Field.Quoted)
            {
                if (b == '"') _field = Field.ClosingQuote;
                return false;
            }
            // Separators in another event's comment can mimic a long row.
            // A real suffix still has to start its data field with a list.
            if (_quotedRecordStart && _depth == 1 && _rootFields == 12 &&
                _field == Field.Start && !Space(b) && b != '{') _ambiguous = true;
            if (b == '"')
            {
                if (_field != Field.Start && _field != Field.ClosingQuote && _headerInField) _ambiguous = true;
                _field = Field.Quoted;
                return false;
            }
            if (_field == Field.ClosingQuote) _field = Field.End;
            if (Space(b)) return false;
            if (b == ',' || b == '}')
            {
                _headerInField = false;
                _field = b == ',' ? Field.Start : Field.End;
                return true;
            }
            if (_field == Field.End && _headerInField) _ambiguous = true;
            _field = b == '{' ? Field.Start : Field.Bare;
            return b == '{';
        }

        internal bool Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_complete) return true;
            if (_depth == 0 && !FindStart(token)) return false;

            while (_index < _count || Fill(token))
            {
                byte b = _buffer[_index++];
                if (_fields == 1 && _timestampLength >= 0 && (_field == Field.Quoted || b != ',' && b != '}'))
                    CaptureTimestamp(b);
                if (_field == Field.Quoted || _quotedDateDigits >= 0) CheckQuotedHeader(b);
                if (!IsDelimiter(b)) continue;
                if (b == '{')
                {
                    _fields++;
                    if (++_depth > MaxDepth) _tooDeep = true;
                }
                else if (b == ',')
                {
                    _fields++;
                    if (_depth == 1) _rootFields++;
                }
                else if (--_depth == 0)
                {
                    _complete = true;
                    return true;
                }
            }
            throw new EventLogReaderTimeoutException();
        }

        // A missing quote can make a brace inside the following comment
        // appear to end the damaged record. Check the suffix without consuming it.
        internal void ConfirmBoundary(CancellationToken token)
        {
            bool ambiguous = _ambiguous || _quotedRecordStart && _rootFields < RequiredFields;
            bool AtNextRecord(int b)
            {
                if (b == -1 && ambiguous) throw new EventLogReaderTimeoutException();
                if (b == -1 || b == '{' && !ambiguous) return true;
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
