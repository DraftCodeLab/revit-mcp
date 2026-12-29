using System;
using System.Collections.Generic;

namespace RevitMCP.Shared.Formulas
{
    public enum FormulaIssueSeverity
    {
        Error,
        Warning
    }

    /// <summary>
    /// One structural error (Revit will reject the formula) or one dimensional hint
    /// (Revit may reject it; the oracle decides).
    /// </summary>
    public sealed class FormulaIssue
    {
        public FormulaIssueSeverity Severity { get; set; }
        public string? Node { get; set; }
        public string? Expected { get; set; }
        public string? Actual { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class FormulaParameterInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Dimension { get; set; } = FormulaDimensions.Unknown;
        public bool IsReporting { get; set; }
        public bool IsInstance { get; set; }
    }

    /// <summary>One subexpression with its source span and nesting depth.</summary>
    public sealed class FormulaFragment
    {
        public string Text { get; set; } = string.Empty;
        public int Start { get; set; }
        public int End { get; set; }
        public int Depth { get; set; }
        public string Kind { get; set; } = string.Empty;
    }

    public sealed class FormulaAnalysis
    {
        public string? Formula { get; set; }
        public string TargetDimension { get; set; } = FormulaDimensions.Unknown;
        public string? ResultDimension { get; set; }
        public List<FormulaIssue> Errors { get; } = new List<FormulaIssue>();
        public List<FormulaIssue> Warnings { get; } = new List<FormulaIssue>();

        /// <summary>Parameters the formula actually references, resolved against the family.</summary>
        public List<FormulaParameterInfo> ReferencedParameters { get; } = new List<FormulaParameterInfo>();

        /// <summary>
        /// Subexpressions, deepest first: used to localize a Revit rejection to the smallest
        /// fragment that Revit also rejects. Never a substitute for Revit's own answer.
        /// </summary>
        public List<FormulaFragment> Fragments { get; } = new List<FormulaFragment>();

        public bool HasBlockingIssues => Errors.Count > 0;

        public FormulaIssue? PrimaryIssue =>
            Errors.Count > 0 ? Errors[0] : (Warnings.Count > 0 ? Warnings[0] : null);
    }

    /// <summary>
    /// Static analysis of a Revit family formula: parameter names (case-sensitive), function names,
    /// arity, operators and dimensions. It never replaces Revit: a formula that has no issues can
    /// still be rejected, and dimensional hints are attached to the Revit error to explain it.
    /// </summary>
    public static class FamilyFormulaAnalyzer
    {
        public static FormulaAnalysis Analyze(
            string? formula,
            string targetDimension,
            IEnumerable<FormulaParameterInfo>? parameters,
            string? targetParameterName = null,
            IReadOnlyDictionary<string, string>? extraUnits = null)
        {
            var analysis = new FormulaAnalysis
            {
                Formula = formula ?? string.Empty,
                TargetDimension = string.IsNullOrEmpty(targetDimension)
                    ? FormulaDimensions.Unknown
                    : targetDimension
            };

            if (string.IsNullOrWhiteSpace(formula))
            {
                // Clearing a formula is always valid.
                return analysis;
            }

            var parser = new Parser(formula!, analysis, parameters, targetParameterName, extraUnits);
            parser.Run();
            return analysis;
        }

        private sealed class Parser
        {
            private static readonly Dictionary<string, string> DefaultUnits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "mm", FormulaDimensions.Length },
                { "cm", FormulaDimensions.Length },
                { "dm", FormulaDimensions.Length },
                { "m", FormulaDimensions.Length },
                { "in", FormulaDimensions.Length },
                { "ft", FormulaDimensions.Length },
                { "mm²", FormulaDimensions.Area },
                { "cm²", FormulaDimensions.Area },
                { "m²", FormulaDimensions.Area },
                { "ft²", FormulaDimensions.Area },
                { "in²", FormulaDimensions.Area },
                { "mm³", FormulaDimensions.Volume },
                { "cm³", FormulaDimensions.Volume },
                { "m³", FormulaDimensions.Volume },
                { "ft³", FormulaDimensions.Volume },
                { "in³", FormulaDimensions.Volume },
                { "deg", FormulaDimensions.Angle },
                { "rad", FormulaDimensions.Angle }
            };

            private readonly string _text;
            private readonly FormulaAnalysis _analysis;
            private readonly FormulaDimensionEvaluator _evaluator;
            private readonly IReadOnlyDictionary<string, string>? _extraUnits;
            private readonly HashSet<string> _reported = new HashSet<string>(StringComparer.Ordinal);

            private List<FormulaToken> _tokens = new List<FormulaToken>();
            private int _position;

            public Parser(
                string text,
                FormulaAnalysis analysis,
                IEnumerable<FormulaParameterInfo>? parameters,
                string? targetName,
                IReadOnlyDictionary<string, string>? extraUnits)
            {
                _text = text;
                _analysis = analysis;
                _extraUnits = extraUnits;
                _evaluator = new FormulaDimensionEvaluator(analysis, parameters, targetName, AddIssue);
            }

            public void Run()
            {
                _tokens = FormulaTokenizer.Tokenize(_text, AddError);
                if (_tokens.Count == 0) return;

                FormulaNode root = ParseExpression();
                if (Peek().Kind != FormulaTokenKind.End)
                {
                    FormulaToken token = Peek();
                    AddError(token.Start, token.End,
                        $"Unexpected '{token.Text}' after the formula. Check the parentheses and operators.");
                }

                CollectFragments(root, 0);
                _analysis.Fragments.Sort((a, b) =>
                {
                    int byDepth = b.Depth.CompareTo(a.Depth);
                    return byDepth != 0 ? byDepth : (b.End - b.Start).CompareTo(a.End - a.Start);
                });

                string result = _evaluator.Evaluate(root);
                _analysis.ResultDimension = result == FormulaDimensions.Unknown ? null : result;

                if (result != FormulaDimensions.Unknown &&
                    FormulaDimensions.IsKnown(_analysis.TargetDimension) &&
                    !FormulaDimensions.Compatible(_analysis.TargetDimension, result))
                {
                    AddIssue(FormulaIssueSeverity.Warning, root.Start, root.End, _analysis.TargetDimension, result,
                        $"The formula returns {FormulaDimensionEvaluator.Describe(result)} but the parameter is {FormulaDimensionEvaluator.Describe(_analysis.TargetDimension)}.");
                }
            }

            private FormulaToken Peek()
            {
                return _position < _tokens.Count ? _tokens[_position] : _tokens[_tokens.Count - 1];
            }

            private FormulaToken Next()
            {
                FormulaToken token = Peek();
                if (_position < _tokens.Count - 1) _position++;
                return token;
            }

            private bool IsSymbol(string text)
            {
                FormulaToken token = Peek();
                return token.Kind == FormulaTokenKind.Symbol && token.Text == text;
            }

            private bool IsNextTokenSymbol(string text)
            {
                if (_position + 1 >= _tokens.Count) return false;
                FormulaToken next = _tokens[_position + 1];
                return next.Kind == FormulaTokenKind.Symbol && next.Text == text;
            }

            private bool TryResolveUnit(string symbol, out string? dimension)
            {
                if (_extraUnits != null && _extraUnits.TryGetValue(symbol, out dimension)) return true;
                return DefaultUnits.TryGetValue(symbol, out dimension);
            }

            private FormulaNode ParseExpression() => ParseComparison();

            private FormulaNode ParseComparison()
            {
                FormulaNode left = ParseAdditive();

                while (Peek().Kind == FormulaTokenKind.Symbol &&
                       (Peek().Text == "<" || Peek().Text == ">" || Peek().Text == "="))
                {
                    FormulaToken op = Next();
                    FormulaNode right = ParseAdditive();
                    left = new BinaryNode(op.Text, left, right);

                    if (Peek().Kind == FormulaTokenKind.Symbol &&
                        (Peek().Text == "<" || Peek().Text == ">" || Peek().Text == "="))
                    {
                        FormulaToken extra = Peek();
                        AddError(extra.Start, extra.End,
                            "Chained comparisons are not supported; combine them with and(a < b, b < c).");
                    }
                }

                return left;
            }

            private FormulaNode ParseAdditive()
            {
                FormulaNode left = ParseMultiplicative();

                while (Peek().Kind == FormulaTokenKind.Symbol && (Peek().Text == "+" || Peek().Text == "-"))
                {
                    FormulaToken op = Next();
                    FormulaNode right = ParseMultiplicative();
                    left = new BinaryNode(op.Text, left, right);
                }

                return left;
            }

            private FormulaNode ParseMultiplicative()
            {
                FormulaNode left = ParseUnary();

                while (Peek().Kind == FormulaTokenKind.Symbol && (Peek().Text == "*" || Peek().Text == "/"))
                {
                    FormulaToken op = Next();
                    FormulaNode right = ParseUnary();
                    left = new BinaryNode(op.Text, left, right);
                }

                return left;
            }

            private FormulaNode ParseUnary()
            {
                if (IsSymbol("-"))
                {
                    FormulaToken op = Next();
                    FormulaNode operand = ParseUnary();
                    return new UnaryNode(op.Text, operand);
                }

                return ParsePower();
            }

            private FormulaNode ParsePower()
            {
                FormulaNode left = ParsePrimary();

                if (IsSymbol("^"))
                {
                    Next();
                    FormulaNode right = ParseUnary();
                    return new BinaryNode("^", left, right);
                }

                return left;
            }

            private FormulaNode ParsePrimary()
            {
                FormulaToken token = Peek();

                if (token.Kind == FormulaTokenKind.Number)
                {
                    Next();
                    string dimension = FormulaDimensions.Number;
                    int end = token.End;

                    FormulaToken unit = Peek();
                    if (unit.Kind == FormulaTokenKind.Identifier && !IsNextTokenSymbol("("))
                    {
                        Next();
                        dimension = TryResolveUnit(unit.Text, out string? unitDimension)
                            ? unitDimension!
                            : FormulaDimensions.Unknown;
                        end = unit.End;
                    }
                    else if (unit.Kind == FormulaTokenKind.Symbol &&
                             (unit.Text == "°" || unit.Text == "\"" || unit.Text == "'"))
                    {
                        // ° is an angle; " (inch) and ' (foot) are lengths.
                        Next();
                        dimension = unit.Text == "°" ? FormulaDimensions.Angle : FormulaDimensions.Length;
                        end = unit.End;
                    }

                    return new NumberNode(token.Number, dimension, token.Start, end);
                }

                if (token.Kind == FormulaTokenKind.String)
                {
                    Next();
                    return new TextNode(token.Start, token.End);
                }

                if (token.Kind == FormulaTokenKind.BracketIdentifier)
                {
                    Next();
                    return new ParameterNode(token.Text, true, token.Start, token.End);
                }

                if (token.Kind == FormulaTokenKind.Identifier)
                {
                    Next();
                    return IsSymbol("(")
                        ? ParseCall(token)
                        : new ParameterNode(token.Text, false, token.Start, token.End);
                }

                if (token.Kind == FormulaTokenKind.Symbol && token.Text == "(")
                {
                    Next();
                    FormulaNode inner = ParseExpression();
                    ExpectCloseParenthesis();
                    return inner;
                }

                if (token.Kind == FormulaTokenKind.End)
                {
                    AddError(token.Start, token.End, "The formula ends unexpectedly.");
                    return new UnknownNode(token.Start, token.End);
                }

                AddError(token.Start, token.End, $"Unexpected '{token.Text}' in the formula.");
                Next();
                return new UnknownNode(token.Start, token.End);
            }

            private FormulaNode ParseCall(FormulaToken name)
            {
                Next(); // '('

                var arguments = new List<FormulaNode>();
                if (!IsSymbol(")"))
                {
                    while (true)
                    {
                        if (Peek().Kind == FormulaTokenKind.End)
                        {
                            AddError(name.Start, Peek().End, $"Unclosed call to {name.Text}(...).");
                            break;
                        }

                        arguments.Add(ParseExpression());

                        if (IsSymbol(","))
                        {
                            Next();
                            continue;
                        }

                        break;
                    }
                }

                int end = ExpectCloseParenthesis();
                return new CallNode(name.Text, arguments, name.Start, end);
            }

            private int ExpectCloseParenthesis()
            {
                if (IsSymbol(")"))
                {
                    return Next().End;
                }

                FormulaToken token = Peek();
                AddError(token.Start, token.End, "Missing ')'.");
                return token.Start;
            }

            private void CollectFragments(FormulaNode node, int depth)
            {
                if (node is UnaryNode unary)
                {
                    AddFragment(node, depth, "unary");
                    CollectFragments(unary.Operand, depth + 1);
                    return;
                }

                if (node is BinaryNode binary)
                {
                    AddFragment(node, depth, "operator");
                    CollectFragments(binary.Left, depth + 1);
                    CollectFragments(binary.Right, depth + 1);
                    return;
                }

                if (node is CallNode call)
                {
                    AddFragment(node, depth, "call");
                    foreach (FormulaNode argument in call.Arguments)
                    {
                        CollectFragments(argument, depth + 1);
                    }
                }
            }

            private void AddFragment(FormulaNode node, int depth, string kind)
            {
                if (node.Start < 0 || node.End <= node.Start || node.End > _text.Length) return;

                _analysis.Fragments.Add(new FormulaFragment
                {
                    Text = _text.Substring(node.Start, node.End - node.Start).Trim(),
                    Start = node.Start,
                    End = node.End,
                    Depth = depth,
                    Kind = kind
                });
            }

            private void AddError(int start, int end, string message)
            {
                AddIssue(FormulaIssueSeverity.Error, start, end, null, null, message);
            }

            private void AddIssue(FormulaIssueSeverity severity, int start, int end, string? expected, string? actual, string message)
            {
                string key = severity + "|" + start + "|" + end + "|" + message;
                if (!_reported.Add(key)) return;

                string nodeText = start >= 0 && end > start && end <= _text.Length
                    ? _text.Substring(start, end - start).Trim()
                    : string.Empty;

                var issue = new FormulaIssue
                {
                    Severity = severity,
                    Node = string.IsNullOrEmpty(nodeText) ? null : nodeText,
                    Expected = expected,
                    Actual = actual,
                    Message = message
                };

                if (severity == FormulaIssueSeverity.Error) _analysis.Errors.Add(issue);
                else _analysis.Warnings.Add(issue);
            }
        }
    }
}
