using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Shared.Text;

namespace RevitMCP.Shared.Formulas
{
    internal sealed class FormulaDimensionEvaluator
    {
        private readonly FormulaAnalysis _analysis;
        private readonly Dictionary<string, FormulaParameterInfo> _parameters;
        private readonly Dictionary<string, FormulaParameterInfo> _parametersCaseInsensitive;
        private readonly string? _targetName;
        private readonly Action<FormulaIssueSeverity, int, int, string?, string?, string> _addIssue;

        public FormulaDimensionEvaluator(
            FormulaAnalysis analysis,
            IEnumerable<FormulaParameterInfo>? parameters,
            string? targetName,
            Action<FormulaIssueSeverity, int, int, string?, string?, string> addIssue)
        {
            _analysis = analysis;
            _targetName = targetName;
            _addIssue = addIssue;

            _parameters = new Dictionary<string, FormulaParameterInfo>(StringComparer.Ordinal);
            _parametersCaseInsensitive = new Dictionary<string, FormulaParameterInfo>(StringComparer.OrdinalIgnoreCase);

            if (parameters != null)
            {
                foreach (FormulaParameterInfo parameter in parameters)
                {
                    if (string.IsNullOrEmpty(parameter.Name)) continue;
                    if (!_parameters.ContainsKey(parameter.Name)) _parameters[parameter.Name] = parameter;
                    if (!_parametersCaseInsensitive.ContainsKey(parameter.Name)) _parametersCaseInsensitive[parameter.Name] = parameter;
                }
            }
        }

        public string Evaluate(FormulaNode node)
        {
            if (node is UnknownNode) return FormulaDimensions.Unknown;
            if (node is NumberNode number) return number.Dimension;
            if (node is TextNode) return FormulaDimensions.Text;
            if (node is ParameterNode parameter) return EvaluateParameter(parameter);

            if (node is UnaryNode unary)
            {
                string operand = Evaluate(unary.Operand);
                if (unary.Op == "-" && (operand == FormulaDimensions.Boolean || operand == FormulaDimensions.Text))
                {
                    AddIssue(FormulaIssueSeverity.Warning, unary, FormulaDimensions.Number, operand,
                        "Only numeric values can be negated.");
                    return FormulaDimensions.Unknown;
                }

                return operand;
            }

            if (node is BinaryNode binary) return EvaluateBinary(binary);
            if (node is CallNode call) return EvaluateCall(call);

            return FormulaDimensions.Unknown;
        }

        public static string Describe(string dimension)
        {
            switch (dimension)
            {
                case FormulaDimensions.Number: return "a unitless Number";
                case FormulaDimensions.Length: return "a Length";
                case FormulaDimensions.Area: return "an Area";
                case FormulaDimensions.Volume: return "a Volume";
                case FormulaDimensions.Angle: return "an Angle";
                case FormulaDimensions.Boolean: return "Yes/No";
                case FormulaDimensions.Text: return "Text";
                case FormulaDimensions.Other: return "another data type";
                default: return "an unknown type";
            }
        }

        private string EvaluateParameter(ParameterNode node)
        {
            if (_parameters.TryGetValue(node.Name, out FormulaParameterInfo? exact))
            {
                RecordReference(exact);
                if (_targetName != null && string.Equals(node.Name, _targetName, StringComparison.Ordinal))
                {
                    _addIssue(FormulaIssueSeverity.Error, node.Start, node.End, null, null,
                        $"The formula cannot reference the parameter it defines ('{node.Name}').");
                }
                else if (exact.IsReporting)
                {
                    AddIssue(FormulaIssueSeverity.Warning, node, null, null,
                        $"'{node.Name}' is a reporting parameter. Revit allows it in a formula only when all of its dimension references point to host elements.");
                }

                return exact.Dimension;
            }

            if (_parametersCaseInsensitive.TryGetValue(node.Name, out FormulaParameterInfo? loose))
            {
                RecordReference(loose);
                // Revit's own message names the parameter and says names are case sensitive;
                // this is a hint, not a block (the oracle still decides).
                AddIssue(FormulaIssueSeverity.Warning, node, null, null,
                    $"Revit parameter names are case-sensitive: use '{loose.Name}', not '{node.Name}'.");
                return loose.Dimension;
            }

            List<string> suggestions = SuggestParameters(node.Name);
            string message = $"Unknown parameter '{node.Name}' in the formula.";
            if (suggestions.Count > 0)
            {
                message += " Did you mean: " + string.Join(", ", suggestions) + "?";
            }

            // A warning, not an error: Definition.Name for built-in parameters can be localized,
            // so only Revit can decide whether the name is valid in a formula.
            AddIssue(FormulaIssueSeverity.Warning, node, null, null, message);
            return FormulaDimensions.Unknown;
        }

        private void RecordReference(FormulaParameterInfo parameter)
        {
            foreach (FormulaParameterInfo existing in _analysis.ReferencedParameters)
            {
                if (string.Equals(existing.Name, parameter.Name, StringComparison.Ordinal))
                {
                    return;
                }
            }

            _analysis.ReferencedParameters.Add(parameter);
        }

        private string EvaluateBinary(BinaryNode node)
        {
            string left = Evaluate(node.Left);
            string right = Evaluate(node.Right);

            switch (node.Op)
            {
                case "+":
                case "-":
                    return Additive(node, left, right);

                case "*":
                    return Multiplicative(node, left, right, isDivide: false);

                case "/":
                    return Multiplicative(node, left, right, isDivide: true);

                case "^":
                    return Power(node, left, right);

                case "<":
                case ">":
                case "=":
                    return Compare(node, left, right);

                default:
                    return FormulaDimensions.Unknown;
            }
        }

        private string Additive(BinaryNode node, string left, string right)
        {
            if (left == FormulaDimensions.Unknown || right == FormulaDimensions.Unknown)
            {
                return FormulaDimensions.Unknown;
            }

            if (!FormulaDimensions.IsNumeric(left) || !FormulaDimensions.IsNumeric(right))
            {
                bool hasText = left == FormulaDimensions.Text || right == FormulaDimensions.Text;
                AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number,
                    !FormulaDimensions.IsNumeric(left) ? left : right,
                    hasText
                        ? "Revit formulas do not support text concatenation or arithmetic ('+' / '-')."
                        : "Only numeric values can be added or subtracted.");
                return FormulaDimensions.Unknown;
            }

            if (left == right) return left;

            if (left == FormulaDimensions.Number || right == FormulaDimensions.Number)
            {
                AddIssue(FormulaIssueSeverity.Warning, node,
                    left == FormulaDimensions.Number ? right : left,
                    FormulaDimensions.Number,
                    "A unitless number cannot be added to or subtracted from a dimensioned value. " +
                    "Use a parameter of the same type, or write the literal with a unit (e.g. 10 mm).");
            }
            else
            {
                AddIssue(FormulaIssueSeverity.Warning, node, left, right,
                    $"Inconsistent dimensions: {Describe(left)} and {Describe(right)} cannot be added or subtracted.");
            }

            return FormulaDimensions.Unknown;
        }

        private string Multiplicative(BinaryNode node, string left, string right, bool isDivide)
        {
            if (left != FormulaDimensions.Unknown && !FormulaDimensions.IsNumeric(left))
            {
                AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number, left,
                    $"Only numeric values can be {(isDivide ? "divided" : "multiplied")}; {Describe(left)} is not numeric.");
                return FormulaDimensions.Unknown;
            }

            if (right != FormulaDimensions.Unknown && !FormulaDimensions.IsNumeric(right))
            {
                AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number, right,
                    $"Only numeric values can be {(isDivide ? "divided" : "multiplied")}; {Describe(right)} is not numeric.");
                return FormulaDimensions.Unknown;
            }

            return isDivide
                ? FormulaDimensions.Divide(left, right)
                : FormulaDimensions.Multiply(left, right);
        }

        private string Compare(BinaryNode node, string left, string right)
        {
            if (left == FormulaDimensions.Text || right == FormulaDimensions.Text)
            {
                AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number, FormulaDimensions.Text,
                    "Revit formulas cannot compare Text values with '=', '<', or '>'.");
                return FormulaDimensions.Boolean;
            }

            if (left == FormulaDimensions.Boolean || right == FormulaDimensions.Boolean)
            {
                AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number, FormulaDimensions.Boolean,
                    "Revit formulas cannot compare Yes/No values with '=', '<', or '>'; use and(), or(), not().");
                return FormulaDimensions.Boolean;
            }

            if (left != FormulaDimensions.Unknown && right != FormulaDimensions.Unknown && left != right)
            {
                AddIssue(FormulaIssueSeverity.Warning, node, left, right,
                    $"Comparisons need the same type on both sides, but they are {Describe(left)} and {Describe(right)}.");
            }

            return FormulaDimensions.Boolean;
        }

        private string Power(BinaryNode node, string left, string right)
        {
            if (right != FormulaDimensions.Number && right != FormulaDimensions.Unknown)
            {
                AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Number, right,
                    "The exponent must be a unitless Number.");
            }

            if (node.Right is NumberNode exponent)
            {
                string? dimension = FormulaDimensions.Power(left, exponent.Value);
                if (dimension == null)
                {
                    if (left != FormulaDimensions.Unknown && left != FormulaDimensions.Other)
                    {
                        AddIssue(FormulaIssueSeverity.Warning, node, FormulaDimensions.Unknown, left,
                            $"{Describe(left)} raised to {exponent.Value} has no Revit dimension.");
                    }
                    return FormulaDimensions.Unknown;
                }

                return dimension;
            }

            return left == FormulaDimensions.Number ? FormulaDimensions.Number : FormulaDimensions.Unknown;
        }

        private string EvaluateCall(CallNode node)
        {
            string name = node.Name.ToLowerInvariant();

            if (!FormulaFunctionTable.TryGet(name, out FormulaFunction function))
            {
                List<string> suggestions = FormulaFunctionTable.Suggest(name).ToList();
                string message = $"Unknown function '{node.Name}'.";
                if (suggestions.Count > 0) message += " Did you mean: " + string.Join(", ", suggestions) + "?";
                _addIssue(FormulaIssueSeverity.Error, node.Start, node.End, null, null, message);
                foreach (FormulaNode argument in node.Arguments) Evaluate(argument);
                return FormulaDimensions.Unknown;
            }

            if (!function.Accepts(node.Arguments.Count))
            {
                _addIssue(FormulaIssueSeverity.Error, node.Start, node.End, null, null,
                    $"{function.Name}() expects {function.ArityText()}, not {node.Arguments.Count}. {function.Rule}");
                return FormulaDimensions.Unknown;
            }

            if (name == "size_lookup")
            {
                return EvaluateSizeLookup(node);
            }

            if (name == "if")
            {
                return EvaluateIf(node);
            }

            if (name == "and" || name == "or" || name == "not")
            {
                foreach (FormulaNode argument in node.Arguments)
                {
                    string dimension = Evaluate(argument);
                    if (dimension != FormulaDimensions.Boolean && dimension != FormulaDimensions.Unknown)
                    {
                        AddIssue(FormulaIssueSeverity.Warning, argument, FormulaDimensions.Boolean, dimension,
                            $"{function.Name}() expects a condition (comparison), not {Describe(dimension)}.");
                    }
                }

                return FormulaDimensions.Boolean;
            }

            string argumentDimension = node.Arguments.Count == 1
                ? Evaluate(node.Arguments[0])
                : FormulaDimensions.Unknown;

            switch (name)
            {
                case "sin":
                case "cos":
                case "tan":
                    RequireDimension(node, argumentDimension, FormulaDimensions.Angle,
                        "The trigonometric functions take an Angle parameter.");
                    return FormulaDimensions.Number;

                case "asin":
                case "acos":
                case "atan":
                    RequireDimension(node, argumentDimension, FormulaDimensions.Number,
                        "The inverse trigonometric functions take a unitless Number (a ratio).");
                    return FormulaDimensions.Angle;

                case "sqrt":
                    if (argumentDimension == FormulaDimensions.Area) return FormulaDimensions.Length;
                    if (argumentDimension == FormulaDimensions.Number ||
                        argumentDimension == FormulaDimensions.Unknown ||
                        argumentDimension == FormulaDimensions.Other)
                    {
                        return FormulaDimensions.Number;
                    }

                    AddIssue(FormulaIssueSeverity.Warning, node,
                        argumentDimension == FormulaDimensions.Length
                            ? FormulaDimensions.Area
                            : FormulaDimensions.Number,
                        argumentDimension,
                        "sqrt() takes an Area (returns Length) or a unitless Number; it cannot take a Length directly.");
                    return FormulaDimensions.Unknown;

                case "abs":
                    return argumentDimension;

                case "exp":
                case "ln":
                case "log":
                    RequireDimension(node, argumentDimension, FormulaDimensions.Number,
                        "This function takes a unitless Number.");
                    return FormulaDimensions.Number;

                case "round":
                case "roundup":
                case "rounddown":
                    RequireDimension(node, argumentDimension, FormulaDimensions.Number,
                        "Rounding takes a unitless Number; divide a length by a unit first (e.g. (Length / 1 mm)).");
                    return FormulaDimensions.Number;

                case "pi":
                    return FormulaDimensions.Number;

                default:
                    return FormulaDimensions.Unknown;
            }
        }

        private string EvaluateSizeLookup(CallNode node)
        {
            // size_lookup(tableParam, "column", defaultIfNotFound, lookupValue1, ...)
            string tableDim = Evaluate(node.Arguments[0]);
            if (tableDim != FormulaDimensions.Text && tableDim != FormulaDimensions.Unknown)
            {
                AddIssue(FormulaIssueSeverity.Warning, node.Arguments[0], FormulaDimensions.Text, tableDim,
                    "The first argument of size_lookup() must be a Text string (\"Table\") or a Text parameter holding the lookup table name.");
            }

            string columnDim = Evaluate(node.Arguments[1]);
            if (columnDim != FormulaDimensions.Text && columnDim != FormulaDimensions.Unknown)
            {
                AddIssue(FormulaIssueSeverity.Warning, node.Arguments[1], FormulaDimensions.Text, columnDim,
                    "The second argument of size_lookup() must be a Text column name (e.g. \"Column\").");
            }

            string defaultDim = Evaluate(node.Arguments[2]);

            for (int i = 3; i < node.Arguments.Count; i++)
            {
                Evaluate(node.Arguments[i]);
            }

            return defaultDim;
        }

        private string EvaluateIf(CallNode node)
        {
            string condition = Evaluate(node.Arguments[0]);
            if (condition != FormulaDimensions.Boolean && condition != FormulaDimensions.Unknown)
            {
                AddIssue(FormulaIssueSeverity.Warning, node.Arguments[0], FormulaDimensions.Boolean, condition,
                    "The first argument of if() must be a comparison (Yes/No).");
            }

            string whenTrue = Evaluate(node.Arguments[1]);
            string whenFalse = Evaluate(node.Arguments[2]);

            if (whenTrue == FormulaDimensions.Unknown) return whenFalse;
            if (whenFalse == FormulaDimensions.Unknown) return whenTrue;
            if (whenTrue == whenFalse) return whenTrue;

            AddIssue(FormulaIssueSeverity.Warning, node, whenTrue, whenFalse,
                $"Both if() results must have the same type, but they are {Describe(whenTrue)} and {Describe(whenFalse)}.");
            return FormulaDimensions.Unknown;
        }

        private void RequireDimension(CallNode node, string actual, string expected, string message)
        {
            if (actual == FormulaDimensions.Unknown || actual == expected || actual == FormulaDimensions.Other)
            {
                return;
            }

            AddIssue(FormulaIssueSeverity.Warning, node.Arguments[0], expected, actual, message);
        }

        private void AddIssue(FormulaIssueSeverity severity, FormulaNode node, string? expected, string? actual, string message)
        {
            _addIssue(severity, node.Start, node.End, expected, actual, message);
        }

        private List<string> SuggestParameters(string name)
        {
            return _parameters.Keys
                .Select(candidate => new { candidate, distance = StringDistance.Levenshtein(candidate, name) })
                .Where(x => x.distance <= 2 || x.candidate.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.distance)
                .Select(x => x.candidate)
                .Take(3)
                .ToList();
        }
    }
}
