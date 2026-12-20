using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace OneSTools.EventLog.Exporter.Manager
{
    // Parse only the two fields used for routing. The general-purpose parser accepts
    // incomplete roots and may recurse indefinitely on malformed quoted fields.
    internal sealed class ClusterListReader
    {
        private readonly string _text;
        private int _position;

        internal ClusterListReader(string text) => _text = text;

        internal List<(string Id, string Name)> Read()
        {
            Require('{');
            SkipFields(2);
            Require('{');
            if (!int.TryParse(Scalar(), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                throw new InvalidDataException();

            var result = new List<(string, string)>();
            for (var i = 0; i < count; i++)
            {
                Require(',');
                Require('{');
                var id = Scalar().ToString();
                Require(',');
                SkipFields(4);
                var name = Scalar().ToString();
                FinishBlock();
                result.Add((id, name));
            }

            Require('}'); // No entries beyond the declared count.
            FinishBlock();
            if (_position != _text.Length) throw new InvalidDataException();
            return result;
        }

        private void SkipFields(int count)
        {
            for (var i = 0; i < count; i++)
            {
                SkipValue(0);
                Require(',');
            }
        }

        private void FinishBlock(int depth = 0)
        {
            while (Take(',')) SkipValue(depth);
            Require('}');
        }

        private void SkipValue(int depth)
        {
            if (!Take('{'))
            {
                Scalar();
                return;
            }

            if (depth >= 128) throw new InvalidDataException();
            if (Take('}')) return;
            SkipValue(depth + 1);
            FinishBlock(depth + 1);
        }

        private ReadOnlySpan<char> Scalar()
        {
            if (Take('"'))
            {
                var start = _position;
                while (true)
                {
                    var quote = _text.IndexOf('"', _position);
                    if (quote < 0) throw new InvalidDataException();
                    _position = quote + 1;
                    if (_position == _text.Length || _text[_position] != '"')
                        return _text.AsSpan(start, quote - start);
                    _position++; // Doubled quote. Preserve the original spelling of names.
                }
            }

            var first = _position;
            while (_position < _text.Length && _text[_position] != ',' && _text[_position] != '}')
            {
                if (_text[_position] == '{' || _text[_position] == '"') throw new InvalidDataException();
                _position++;
            }
            var value = _text.AsSpan(first, _position - first).Trim();
            if (value.IsEmpty) throw new InvalidDataException();
            return value;
        }

        private bool Take(char expected)
        {
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position])) _position++;
            if (_position == _text.Length || _text[_position] != expected) return false;
            _position++;
            return true;
        }

        private void Require(char expected)
        {
            if (!Take(expected)) throw new InvalidDataException();
        }
    }
}
