using System.Globalization;
using System.Text;
using UbaDb.Common;

namespace UbaDb.Sql;

public enum TokenType { Identifier, QuotedIdentifier, Number, String, Symbol, End }

public sealed record Token(TokenType Type, string Text, int Position, object? Value = null);

/// <summary>
/// Analizador léxico: convierte el texto SQL en una secuencia de tokens.
/// Las palabras clave no se distinguen acá: salen como identificadores y el Parser decide.
/// </summary>
public sealed class Lexer
{
    private static readonly string[] TwoCharSymbols = { "<>", "!=", "<=", ">=" };

    private readonly string _text;
    private int _pos;

    public Lexer(string text) => _text = text;

    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        while (true)
        {
            SkipWhitespaceAndComments();
            if (_pos >= _text.Length)
            {
                tokens.Add(new Token(TokenType.End, "", _pos));
                return tokens;
            }

            char c = _text[_pos];
            int start = _pos;

            if (char.IsLetter(c) || c == '_')
            {
                while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_')) _pos++;
                tokens.Add(new Token(TokenType.Identifier, _text[start.._pos], start));
            }
            else if (char.IsDigit(c))
            {
                tokens.Add(ReadNumber());
            }
            else if (c == '\'')
            {
                tokens.Add(new Token(TokenType.String, ReadQuoted('\''), start));
            }
            else if (c == '"')
            {
                tokens.Add(new Token(TokenType.QuotedIdentifier, ReadQuoted('"'), start));
            }
            else
            {
                string? two = _pos + 1 < _text.Length ? _text.Substring(_pos, 2) : null;
                if (two is not null && TwoCharSymbols.Contains(two))
                {
                    _pos += 2;
                    tokens.Add(new Token(TokenType.Symbol, two == "!=" ? "<>" : two, start));
                }
                else if ("()*,;.+-/%=<>".Contains(c))
                {
                    _pos++;
                    tokens.Add(new Token(TokenType.Symbol, c.ToString(), start));
                }
                else
                {
                    throw new SqlSyntaxException($"Carácter inesperado '{c}' en la posición {_pos}");
                }
            }
        }
    }

    private void SkipWhitespaceAndComments()
    {
        while (_pos < _text.Length)
        {
            if (char.IsWhiteSpace(_text[_pos])) _pos++;
            else if (_text[_pos] == '-' && _pos + 1 < _text.Length && _text[_pos + 1] == '-')
            {
                while (_pos < _text.Length && _text[_pos] != '\n') _pos++;
            }
            else break;
        }
    }

    private Token ReadNumber()
    {
        int start = _pos;
        while (_pos < _text.Length && char.IsDigit(_text[_pos])) _pos++;
        bool isDouble = false;
        if (_pos + 1 < _text.Length && _text[_pos] == '.' && char.IsDigit(_text[_pos + 1]))
        {
            isDouble = true;
            _pos++;
            while (_pos < _text.Length && char.IsDigit(_text[_pos])) _pos++;
        }
        string text = _text[start.._pos];
        if (isDouble)
            return new Token(TokenType.Number, text, start, double.Parse(text, CultureInfo.InvariantCulture));
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
            throw new SqlSyntaxException($"Número fuera de rango: {text}");
        return new Token(TokenType.Number, text, start, value);
    }

    /// <summary>Lee un literal entre comillas. La comilla se escapa duplicándola ('' o "").</summary>
    private string ReadQuoted(char quote)
    {
        int start = _pos;
        _pos++; // comilla de apertura
        var sb = new StringBuilder();
        while (true)
        {
            if (_pos >= _text.Length)
                throw new SqlSyntaxException($"Falta cerrar la comilla abierta en la posición {start}");
            char c = _text[_pos++];
            if (c == quote)
            {
                if (_pos < _text.Length && _text[_pos] == quote) { sb.Append(quote); _pos++; }
                else return sb.ToString();
            }
            else sb.Append(c);
        }
    }
}
