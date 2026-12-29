using System;
using System.Collections.Generic;
using System.Globalization;

namespace RevitMCP.Shared.Formulas
{
    internal static class FormulaTokenizer
    {
        public static List<FormulaToken> Tokenize(string text, Action<int, int, string> addError)
        {
            var tokens = new List<FormulaToken>();
            int i = 0;

            while (i < text.Length)
            {
                char c = text[i];

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                int start = i;

                if (char.IsDigit(c) || (c == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
                {
                    i++;
                    while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;

                    string raw = text.Substring(start, i - start);
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    {
                        addError(start, i, $"'{raw}' is not a valid number.");
                        value = 0;
                    }

                    tokens.Add(new FormulaToken(FormulaTokenKind.Number, raw, value, start, i));
                    continue;
                }

                if (IsIdentifierChar(c))
                {
                    i++;
                    while (i < text.Length &&
                           (IsIdentifierContinuationChar(text[i]) ||
                            (text[i] == '.' && i + 1 < text.Length && IsIdentifierChar(text[i + 1]))))
                    {
                        i++;
                    }
                    tokens.Add(new FormulaToken(FormulaTokenKind.Identifier, text.Substring(start, i - start), 0, start, i));
                    continue;
                }

                if (c == '[')
                {
                    int close = text.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        addError(i, text.Length,
                            "Unclosed '['. Parameter names with spaces must be written as [Name].");
                        i = text.Length;
                        continue;
                    }

                    string name = text.Substring(i + 1, close - i - 1).Trim();
                    tokens.Add(new FormulaToken(FormulaTokenKind.BracketIdentifier, name, 0, i, close + 1));
                    i = close + 1;
                    continue;
                }

                if (c == '"')
                {
                    // A quote right after a number is the inch mark of an imperial literal
                    // (1/2", 1'-6"), not the start of a lookup-table name.
                    if (IsUnitSuffixContext(text, i))
                    {
                        tokens.Add(new FormulaToken(FormulaTokenKind.Symbol, "\"", 0, i, i + 1));
                        i++;
                        continue;
                    }

                    int close = text.IndexOf('"', i + 1);
                    if (close < 0)
                    {
                        addError(i, text.Length, "Unclosed string literal.");
                        i = text.Length;
                        continue;
                    }

                    tokens.Add(new FormulaToken(FormulaTokenKind.String, text.Substring(i + 1, close - i - 1), 0, i, close + 1));
                    i = close + 1;
                    continue;
                }

                if ((c == '<' || c == '>' || c == '=' || c == '!') &&
                    i + 1 < text.Length && text[i + 1] == '=')
                {
                    string op = text.Substring(i, 2);
                    string message = c == '!'
                        ? "Revit has no '!=' operator; use not(a = b)."
                        : $"Revit does not support '{op}'; use not(a > b) for a >= b and not(a < b) for a <= b.";
                    addError(i, i + 2, message);
                    tokens.Add(new FormulaToken(FormulaTokenKind.Symbol, op, 0, i, i + 2));
                    i += 2;
                    continue;
                }

                if (c == '<' && i + 1 < text.Length && text[i + 1] == '>')
                {
                    addError(i, i + 2, "Revit has no '<>' operator; use not(a = b).");
                    tokens.Add(new FormulaToken(FormulaTokenKind.Symbol, "<>", 0, i, i + 2));
                    i += 2;
                    continue;
                }

                if ("+-*/^(),<>=°'".IndexOf(c) >= 0)
                {
                    tokens.Add(new FormulaToken(FormulaTokenKind.Symbol, c.ToString(), 0, i, i + 1));
                    i++;
                    continue;
                }

                addError(i, i + 1, c == '.'
                    ? "Unexpected '.'. Parameter names with dots or spaces must be written in brackets, e.g. [A.B]."
                    : $"Unexpected character '{c}'.");
                i++;
            }

            tokens.Add(new FormulaToken(FormulaTokenKind.End, string.Empty, 0, text.Length, text.Length));
            return tokens;
        }

        private static bool IsIdentifierChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_' || c == '$';
        }

        private static bool IsIdentifierContinuationChar(char c)
        {
            return IsIdentifierChar(c) || c == '²' || c == '³';
        }

        private static bool IsUnitSuffixContext(string text, int quoteIndex)
        {
            for (int i = quoteIndex - 1; i >= 0; i--)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c)) continue;
                return char.IsDigit(c) || c == '.';
            }

            return false;
        }
    }
}
