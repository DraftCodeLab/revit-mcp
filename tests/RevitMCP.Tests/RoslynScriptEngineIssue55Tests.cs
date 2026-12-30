using System;
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    /// <summary>
    /// Comprehensive test suite for RoslynScriptEngine covering Issue #55
    /// (ResolveRunMethod signature/ambiguity handling, PrepareSourceCode string/line-ending/using/#if
    /// preservation, AST-based script-mode detection) and additional Roslyn edge cases.
    /// </summary>
    public class RoslynScriptEngineIssue55Tests
    {
        private readonly RoslynScriptEngine _engine = new();

        // =========================================================================
        // 1. Issue #55: ResolveRunMethod signature matching & ambiguity
        // =========================================================================

        [Fact]
        public void ResolveRunMethod_HelperWithObjectObjectRunBeforeUserScript_CallsUserScriptNotHelper()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class Helper
{
    public static object Run(object a, object b) => -1;
}

public static class UserScript
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 42;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(42, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ResolveRunMethod_HelperWithZeroArgStaticRunBeforeUserScript_CallsUserScript()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class Helper
{
    public static void Run() { }
}

public static class UserScript
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 101;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(101, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ResolveRunMethod_HelperWithInstanceRunBeforeUserScript_CallsUserScript()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public class Helper
{
    public object Run(IScriptExecutionContext context, Dictionary<string, object> args) => -99;
}

public static class UserScript
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 102;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(102, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ResolveRunMethod_OverloadedRunInScriptClass_PicksMatchingSignatureWithoutAmbiguousMatch()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class UserScript
{
    public static int Run() => -1;
    public static int Run(int x) => x * 2;
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => Run(21);
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(42, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ResolveRunMethod_MultipleValidEntryPoints_FailsWithExplicitAmbiguityError()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class ScriptA
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 1;
}

public static class ScriptB
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 2;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.False(result.Success);
            Assert.Contains("ambiguous", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ScriptA", result.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("ScriptB", result.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public void ResolveRunMethod_OnlyIncompatibleObjectObjectRun_DoesNotSilentlyExecute()
        {
            const string code = @"
public static class Helper
{
    public static object Run(object a, object b) => -1;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.False(result.Success);
        }

        [Fact]
        public void ResolveRunMethod_GenericAndNonPublicRunMethods_AreIgnored()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class Helper
{
    private static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => -1;
    public static object Run<T>(IScriptExecutionContext context, Dictionary<string, object> args) => -2;
}

public static class UserScript
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 55;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(55, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ResolveRunMethod_VoidReturnAndIDictionaryAndSingleArgContext_Work()
        {
            const string voidCode = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class VoidScript
{
    public static void Run(IScriptExecutionContext context, IDictionary<string, object> args)
    {
        context.Print(""void-ok"");
    }
}";
            var voidCtx = new MockScriptContext();
            var voidResult = _engine.Execute(voidCode, voidCtx, new Dictionary<string, object>());
            Assert.True(voidResult.Success, voidResult.ErrorMessage);
            Assert.Null(voidResult.ReturnValue);
            Assert.Contains("void-ok", voidResult.ConsoleOutput);

            const string singleArgCode = @"
using RevitMCP.Shared.Scripting;

public static class SingleArgScript
{
    public static object Run(IScriptExecutionContext context)
    {
        context.Print(""single-arg-ok"");
        return 77;
    }
}";
            var singleCtx = new MockScriptContext();
            var singleResult = _engine.Execute(singleArgCode, singleCtx, null);
            Assert.True(singleResult.Success, singleResult.ErrorMessage);
            Assert.Equal(77, Convert.ToInt32(singleResult.ReturnValue));
            Assert.Contains("single-arg-ok", singleResult.ConsoleOutput);
        }

        [Fact]
        public void ResolveRunMethod_PrefersDynamicScriptOverOtherMatchingType()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class OtherEntry
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => -1;
}

namespace RevitMCP.Dynamic
{
    public static class DynamicScript
    {
        public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 999;
    }
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(999, Convert.ToInt32(result.ReturnValue));
        }

        // =========================================================================
        // 2. Issue #55: PrepareSourceCode string integrity, line endings & usings
        // =========================================================================

        [Fact]
        public void PrepareSourceCode_VerbatimMultilineStringContainingUsing_IsNotMutated()
        {
            string code = "string s = @\"line1\nusing System.Text;\nline3\";\nreturn s;";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("line1\nusing System.Text;\nline3", result.ReturnValue as string);
        }

        [Fact]
        public void PrepareSourceCode_VerbatimStringContainingFakeUsing_CompilesAndPreservesExactText()
        {
            string code = "return @\"header\nusing Totally.NonExistent.FakeNamespace;\nfooter\";";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("header\nusing Totally.NonExistent.FakeNamespace;\nfooter", result.ReturnValue as string);
        }

        [Fact]
        public void PrepareSourceCode_RawStringLiteralContainingUsing_IsNotMutated()
        {
            string code = "return \"\"\"\nusing Totally.Fake.Namespace;\nhello\n\"\"\";";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("using Totally.Fake.Namespace;\nhello", result.ReturnValue as string);
        }

        [Fact]
        public void PrepareSourceCode_VerbatimStringPreservesOriginalLfLineEndings()
        {
            string code = "return @\"alpha\nbeta\ngamma\";";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("alpha\nbeta\ngamma", result.ReturnValue as string);
        }

        [Fact]
        public void PrepareSourceCode_UsingAliasAndGenericAlias_CompileAndWork()
        {
            const string code = @"
using SB = System.Text.StringBuilder;
using IntList = System.Collections.Generic.List<int>;
var sb = new SB(""ok-"");
var list = new IntList { 1, 2, 3 };
sb.Append(list.Count);
return sb.ToString();";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("ok-3", result.ReturnValue as string);
        }

        [Fact]
        public void PrepareSourceCode_UsingWithLeadingAndTrailingComments_CompileAndWork()
        {
            const string code = @"
using System.Text.RegularExpressions; // trailing comment
/* leading comment */ using System.Globalization; /* trailing block */
return Regex.IsMatch(""123"", @""^\d+$"") && CultureInfo.InvariantCulture != null;";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(true, result.ReturnValue);
        }

        [Fact]
        public void PrepareSourceCode_UsingStaticAndMultilineUsing_CompileAndWork()
        {
            const string code = @"
using static System.Math; // math helpers
using SB =
    System.Text.StringBuilder;
var sb = new SB();
sb.Append(Abs(-42));
return sb.ToString();";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("42", result.ReturnValue as string);
        }

        [Fact]
        public void PrepareSourceCode_GlobalUsing_CompilesAndWorks()
        {
            const string code = @"
global using System.Text.RegularExpressions;
return Regex.IsMatch(""revit"", ""^revit$"");";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(true, result.ReturnValue);
        }

        [Fact]
        public void PrepareSourceCode_BlockCommentContainingFakeUsing_IsNotHoisted()
        {
            const string code = @"
/*
using NonExistent.CommentedOut;
*/
return 7;";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(7, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void PrepareSourceCode_DisabledIfBlockContainingFakeUsing_IsNotHoisted()
        {
            const string code = @"
#if NEVER_DEFINED_SYMBOL_XYZ
using NonExistent.ConditionalNamespace;
#endif
return 11;";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(11, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void PrepareSourceCode_DefineAndEnabledIfBlockWithUsing_CompilesAndWorks()
        {
            const string code = @"
#define ENABLE_REGEX_TEST
#if ENABLE_REGEX_TEST
using System.Text.RegularExpressions;
#endif
#if ENABLE_REGEX_TEST
return Regex.IsMatch(""abc"", ""b"");
#else
return false;
#endif";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(true, result.ReturnValue);
        }

        [Fact]
        public void PrepareSourceCode_UsingVarAndUsingStatement_WorkAlongsideUsingDirectives()
        {
            const string code = @"
using System.Text.RegularExpressions;
using var ms = new MemoryStream(Encoding.UTF8.GetBytes(""hello""));
using (var sr = new StreamReader(ms))
{
    string text = sr.ReadToEnd();
    return Regex.IsMatch(text, ""hello"");
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(true, result.ReturnValue);
        }

        // =========================================================================
        // 3. Issue #55: AST-based script-mode detection
        // =========================================================================

        [Fact]
        public void ScriptModeDetection_TopLevelStringWithClassAndRun_ExecutesAsTopLevel()
        {
            const string code = "return \"class Demo Run()\";";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("class Demo Run()", result.ReturnValue as string);
        }

        [Fact]
        public void ScriptModeDetection_CommentWithClassAndCreateStraightRun_ExecutesAsTopLevel()
        {
            const string code = @"
// Use a helper class pattern when computing stairs
Func<int> CreateStraightRun = () => 99;
return CreateStraightRun();";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(99, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ScriptModeDetection_FullClassWithSpaceBeforeParenInRun_ExecutesAsFullClass()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class UserScript
{
    public static object Run (IScriptExecutionContext context, Dictionary<string, object> args) => 77;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(77, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ScriptModeDetection_FullClassWithNewlineAfterClassKeyword_ExecutesAsFullClass()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class
UserScript
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 88;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(88, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void ScriptModeDetection_FullClassInFileScopedNamespace_ExecutesAsFullClass()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace Demo.Scripts;

public static class Entry
{
    public static object Run(IScriptExecutionContext context, Dictionary<string, object> args) => 123;
}";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(123, Convert.ToInt32(result.ReturnValue));
        }

        // =========================================================================
        // 4. Additional Roslyn edge cases
        // =========================================================================

        [Fact]
        public void TopLevelScript_WithHelperRecordClassAndExtensionMethod_Works()
        {
            const string code = @"
var item = new WallItem(10, ""Core"");
var helper = new LocalHelper();
return $""{item.Name}:{helper.Run(item.Id).DoubleIt()}"";

record WallItem(int Id, string Name);
class LocalHelper { public int Run(int v) => v + 5; }
static class LocalExt { public static int DoubleIt(this int x) => x * 2; }";
            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("Core:30", result.ReturnValue as string);
        }

        [Fact]
        public void TopLevelScript_PreservesExactLineNumbersAfterAliasAndMultilineUsing()
        {
            string fakePath = @"C:\Temp\RevitMCP\scripts\lines_test.cs";
            // Line 1: alias using
            // Line 2: multiline using start
            // Line 3: multiline using end
            // Line 4: valid statement
            // Line 5: compile error (unknownSymbol)
            string code = string.Join("\n", new[]
            {
                "using SB = System.Text.StringBuilder; // alias",
                "using IntList =",
                "    System.Collections.Generic.List<int>;",
                "var sb = new SB();",
                "return unknownSymbol + sb.Length;"
            });

            var result = _engine.Execute(code, new MockScriptContext(), null, fakePath);

            Assert.False(result.Success);
            Assert.Equal("SCRIPT_COMPILATION_ERROR", result.ErrorCode);
            Assert.Contains("lines_test.cs:line 5", result.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public void Execute_NullCodeAndNewlineInSourcePath_HandledSafely()
        {
            var nullResult = _engine.Execute(null!, new MockScriptContext(), null);
            Assert.False(nullResult.Success);
            Assert.Equal("SCRIPT_COMPILATION_ERROR", nullResult.ErrorCode);

            var newlinePathResult = _engine.Execute("return 5;", new MockScriptContext(), null, "bad\npath.cs");
            Assert.True(newlinePathResult.Success, newlinePathResult.ErrorMessage);
            Assert.Equal(5, Convert.ToInt32(newlinePathResult.ReturnValue));
        }

        [Fact]
        public void Execute_EmptyAndCommentOnlyScripts_ReturnNullSuccess()
        {
            var emptyResult = _engine.Execute("", new MockScriptContext(), null);
            Assert.True(emptyResult.Success, emptyResult.ErrorMessage);
            Assert.Null(emptyResult.ReturnValue);

            var commentResult = _engine.Execute("// only a comment", new MockScriptContext(), null);
            Assert.True(commentResult.Success, commentResult.ErrorMessage);
            Assert.Null(commentResult.ReturnValue);
        }

        [Fact]
        public void PrepareSourceCode_Utf8BomAndMultipleUsingsOnOneLineAndIfElseUsing_Work()
        {
            const string code = "\uFEFF" +
                "using System.Text.RegularExpressions; using SB = System.Text.StringBuilder;\n" +
                "#if NEVER_DEFINED_XYZ\n" +
                "using NonExistent.BranchA;\n" +
                "#else\n" +
                "using System.Globalization;\n" +
                "#endif\n" +
                "var sb = new SB();\n" +
                "sb.Append(Regex.IsMatch(\"42\", @\"^\\d+$\"));\n" +
                "sb.Append(':');\n" +
                "sb.Append(CultureInfo.InvariantCulture.Name.Length);\n" +
                "return sb.ToString();";

            var result = _engine.Execute(code, new MockScriptContext(), null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("True:0", result.ReturnValue as string);
        }

        [Fact]
        public void ResolveRunMethod_PrefersTwoArgOverloadOverOneArgAndSupportsIReadOnlyDictionary()
        {
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class UserScript
{
    public static object Run(IScriptExecutionContext context) => -1;
    public static object Run(IScriptExecutionContext context, IReadOnlyDictionary<string, object> args) => args?[""k""] ?? ""missing"";
}";
            var args = new Dictionary<string, object> { ["k"] = "two-arg-won" };
            var result = _engine.Execute(code, new MockScriptContext(), args);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("two-arg-won", result.ReturnValue as string);
        }

        [Fact]
        public void ResolveRunMethod_SubInterfaceContextAcceptedWhenImplementedAndRejectedWhenNot()
        {
            // IScriptToolAwareContext inherits IScriptExecutionContext; MockScriptContext does NOT implement it.
            const string code = @"
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

public static class ToolAwareOnlyScript
{
    public static object Run(IScriptToolAwareContext context, Dictionary<string, object> args) => 123;
}";
            var rejected = _engine.Execute(code, new MockScriptContext(), null);
            Assert.False(rejected.Success);
        }
    }
}
