using System.Collections.Generic;

namespace RevitMCP.Shared.Formulas
{
    internal enum FormulaTokenKind
    {
        Number,
        Identifier,
        BracketIdentifier,
        String,
        Symbol,
        End
    }

    internal sealed class FormulaToken
    {
        public FormulaToken(FormulaTokenKind kind, string text, double number, int start, int end)
        {
            Kind = kind;
            Text = text;
            Number = number;
            Start = start;
            End = end;
        }

        public FormulaTokenKind Kind { get; }
        public string Text { get; }
        public double Number { get; }
        public int Start { get; }
        public int End { get; }
    }

    internal abstract class FormulaNode
    {
        protected FormulaNode(int start, int end)
        {
            Start = start;
            End = end;
        }

        public int Start { get; }
        public int End { get; }
    }

    internal sealed class UnknownNode : FormulaNode
    {
        public UnknownNode(int start, int end) : base(start, end) { }
    }

    internal sealed class NumberNode : FormulaNode
    {
        public NumberNode(double value, string dimension, int start, int end) : base(start, end)
        {
            Value = value;
            Dimension = dimension;
        }

        public double Value { get; }
        public string Dimension { get; }
    }

    internal sealed class TextNode : FormulaNode
    {
        public TextNode(int start, int end) : base(start, end) { }
    }

    internal sealed class ParameterNode : FormulaNode
    {
        public ParameterNode(string name, bool bracketed, int start, int end) : base(start, end)
        {
            Name = name;
            Bracketed = bracketed;
        }

        public string Name { get; }
        public bool Bracketed { get; }
    }

    internal sealed class UnaryNode : FormulaNode
    {
        public UnaryNode(string op, FormulaNode operand) : base(operand.Start, operand.End)
        {
            Op = op;
            Operand = operand;
        }

        public string Op { get; }
        public FormulaNode Operand { get; }
    }

    internal sealed class BinaryNode : FormulaNode
    {
        public BinaryNode(string op, FormulaNode left, FormulaNode right)
            : base(left.Start, right.End)
        {
            Op = op;
            Left = left;
            Right = right;
        }

        public string Op { get; }
        public FormulaNode Left { get; }
        public FormulaNode Right { get; }
    }

    internal sealed class CallNode : FormulaNode
    {
        public CallNode(string name, List<FormulaNode> arguments, int start, int end) : base(start, end)
        {
            Name = name;
            Arguments = arguments;
        }

        public string Name { get; }
        public List<FormulaNode> Arguments { get; }
    }
}
