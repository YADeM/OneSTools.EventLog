using System;
using System.Text;
using System.Threading;
using OneSTools.BracketsFile;

namespace OneSTools.EventLog
{
    // Parse only a bounded, complete frame. Do not let malformed input drive
    // unbounded recursion in BracketsParser or allocate a node per input byte.
    internal ref struct LgpRecordParser
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private ReadOnlySpan<byte> _remaining;
        private readonly CancellationToken _token;
        private int _fields;

        internal LgpRecordParser(ReadOnlySpan<byte> bytes, CancellationToken token)
        {
            _remaining = bytes;
            _token = token;
            _fields = 0;
        }

        private byte Peek()
        {
            if (_remaining.IsEmpty) throw new FormatException();
            return _remaining[0];
        }

        private byte SkipSpace()
        {
            byte b;
            while ((b = Peek()) == ' ' || b == '\t' || b == '\r' || b == '\n')
            {
                if ((_remaining.Length & 0xFFFF) == 0) _token.ThrowIfCancellationRequested();
                _remaining = _remaining.Slice(1);
            }
            return b;
        }

        internal BracketsNode Parse()
        {
            var root = List(1);
            if (!_remaining.IsEmpty) throw new FormatException();
            return root;
        }

        private BracketsNode List(int depth)
        {
            if (depth > LgpRecordReader.MaxDepth || Peek() != '{') throw new FormatException();
            _remaining = _remaining.Slice(1);
            var result = new BracketsNode();
            if (SkipSpace() != '}')
            {
                while (true)
                {
                    _token.ThrowIfCancellationRequested();
                    if (++_fields > LgpRecordReader.MaxFields) throw new FormatException();
                    result.Nodes.Add(SkipSpace() == '{' ? List(depth + 1) : Value());
                    if (SkipSpace() == '}') break;
                    if (Peek() != ',') throw new FormatException();
                    _remaining = _remaining.Slice(1);
                }
            }
            _remaining = _remaining.Slice(1);
            return result;
        }

        private BracketsNode Value()
        {
            ReadOnlySpan<byte> value;
            if (Peek() == '"')
            {
                _remaining = _remaining.Slice(1);
                var start = _remaining;
                while (true)
                {
                    _token.ThrowIfCancellationRequested();
                    int end = _remaining.IndexOf((byte)'"');
                    if (end < 0) throw new FormatException();
                    _remaining = _remaining.Slice(end + 1);
                    if (Peek() != '"') break;
                    // Keep doubled quotes as in the original event presentation.
                    _remaining = _remaining.Slice(1);
                }
                value = start.Slice(0, start.Length - _remaining.Length - 1);
            }
            else
            {
                int end = _remaining.IndexOfAny((byte)',', (byte)'}');
                if (end < 1) throw new FormatException();
                value = _remaining.Slice(0, end);
                if (value.IndexOfAny((byte)'{', (byte)'"') >= 0) throw new FormatException();
                _remaining = _remaining.Slice(end);
            }
            return new BracketsNode(Utf8.GetString(value));
        }
    }
}
