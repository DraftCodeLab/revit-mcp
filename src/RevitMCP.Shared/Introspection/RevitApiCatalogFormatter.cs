using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Shared.Introspection
{
    internal static class RevitApiCatalogFormatter
    {
        private static readonly HashSet<string> PrimitiveAliases = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Boolean", "System.Byte", "System.SByte", "System.Char",
            "System.Decimal", "System.Double", "System.Single", "System.Int16",
            "System.Int32", "System.Int64", "System.UInt16", "System.UInt32",
            "System.UInt64", "System.Object", "System.String", "System.Void"
        };

        public static string FormatTypeDeclaration(Type type)
        {
            string modifier = type.IsEnum ? "enum"
                : type.IsInterface ? "interface"
                : type.IsValueType ? "struct"
                : type.IsAbstract && type.IsSealed ? "static class"
                : type.IsAbstract ? "abstract class"
                : "class";

            var sb = new StringBuilder("public ");
            sb.Append(modifier).Append(' ').Append(ShortTypeName(type));

            if (type.BaseType != null && type.BaseType.FullName != "System.Object" && !type.IsEnum && !type.IsValueType)
            {
                sb.Append(" : ").Append(TypeName(type.BaseType));
            }

            return sb.ToString();
        }

        public static string FormatMember(MemberInfo member) => member switch
        {
            ConstructorInfo constructor => FormatConstructor(constructor),
            MethodInfo method => FormatMethod(method),
            PropertyInfo property => FormatProperty(property),
            FieldInfo field => FormatField(field),
            EventInfo eventInfo => FormatEvent(eventInfo),
            _ => member.Name
        };

        private static string FormatConstructor(ConstructorInfo constructor)
        {
            var sb = new StringBuilder("public ");
            Type? declaring = constructor.DeclaringType;
            sb.Append(declaring != null ? ShortTypeName(declaring) : ".ctor").Append('(');
            AppendParameters(sb, constructor.GetParameters());
            return sb.Append(')').ToString();
        }

        private static string FormatMethod(MethodInfo method)
        {
            var sb = new StringBuilder("public ");
            if (method.IsStatic) sb.Append("static ");
            if (method.IsAbstract) sb.Append("abstract ");
            else if (method.IsVirtual && !method.IsFinal) sb.Append("virtual ");
            sb.Append(TypeName(method.ReturnType)).Append(' ').Append(method.Name);

            if (method.IsGenericMethodDefinition)
            {
                sb.Append('<').Append(string.Join(", ", method.GetGenericArguments().Select(a => a.Name))).Append('>');
            }

            sb.Append('(');
            AppendParameters(sb, method.GetParameters());
            return sb.Append(')').ToString();
        }

        private static string FormatProperty(PropertyInfo property)
        {
            var sb = new StringBuilder("public ");
            MethodInfo? getter = property.GetGetMethod(true);
            MethodInfo? setter = property.GetSetMethod(true);
            if ((getter != null && getter.IsStatic) || (setter != null && setter.IsStatic)) sb.Append("static ");

            sb.Append(TypeName(property.PropertyType)).Append(' ').Append(property.Name);

            ParameterInfo[] indexParameters = property.GetIndexParameters();
            if (indexParameters.Length > 0)
            {
                sb.Append('[');
                AppendParameters(sb, indexParameters);
                sb.Append(']');
            }

            sb.Append(" { ");
            if (getter != null) sb.Append("get; ");
            if (setter != null) sb.Append("set; ");
            return sb.Append('}').ToString();
        }

        private static string FormatField(FieldInfo field)
        {
            var sb = new StringBuilder("public ");
            if (field.IsLiteral) sb.Append("const ");
            else
            {
                if (field.IsStatic) sb.Append("static ");
                if (field.IsInitOnly) sb.Append("readonly ");
            }

            sb.Append(TypeName(field.FieldType)).Append(' ').Append(field.Name);

            if (field.IsLiteral)
            {
                try { sb.Append(" = ").Append(FormatDefaultValue(field.GetRawConstantValue())); }
                catch (Exception caughtEx) { ExceptionTrace.Log("RevitApiCatalogFormatter", caughtEx); }
            }

            return sb.ToString();
        }

        private static string FormatEvent(EventInfo eventInfo)
        {
            Type? handlerType = eventInfo.EventHandlerType;
            return "public event " + (handlerType != null ? TypeName(handlerType) : "delegate") + " " + eventInfo.Name;
        }

        private static void AppendParameters(StringBuilder sb, ParameterInfo[] parameters)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                ParameterInfo parameter = parameters[i];

                if (IsParamArray(parameter))
                {
                    sb.Append("params ").Append(TypeName(parameter.ParameterType));
                }
                else if (parameter.ParameterType.IsByRef)
                {
                    sb.Append(parameter.IsOut ? "out " : "ref ");
                    Type? element = parameter.ParameterType.GetElementType();
                    sb.Append(element != null ? TypeName(element) : TypeName(parameter.ParameterType));
                }
                else
                {
                    sb.Append(TypeName(parameter.ParameterType));
                }

                sb.Append(' ').Append(parameter.Name);
                if (parameter.HasDefaultValue) sb.Append(" = ").Append(FormatDefaultValue(parameter.DefaultValue));
            }
        }

        public static bool IsParamArray(ParameterInfo parameter)
        {
            try
            {
                return parameter.GetCustomAttributesData().Any(a => a.AttributeType.FullName == "System.ParamArrayAttribute");
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("RevitApiCatalogFormatter", caughtEx);
                return false;
            }
        }

        public static string FormatDefaultValue(object? value)
        {
            if (value == null || value == DBNull.Value || value == Missing.Value) return "null";
            if (value is string text) return "\"" + text.Replace("\"", "\\\"") + "\"";
            if (value is bool flag) return flag ? "true" : "false";
            if (value is char ch) return "'" + ch + "'";
            if (value.GetType().IsEnum) return value.ToString() ?? string.Empty;
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "default";
        }

        public static string TypeName(Type type)
        {
            if (type == null) return "object";
            if (type.IsByRef) return TypeName(type.GetElementType() ?? type) + "&";
            if (type.IsArray) return TypeName(type.GetElementType() ?? type) + "[" + new string(',', Math.Max(0, type.GetArrayRank() - 1)) + "]";
            if (type.IsGenericParameter) return type.Name;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>)) return TypeName(type.GetGenericArguments()[0]) + "?";
            if (type.IsGenericType)
            {
                string baseName = StripArity(type.GetGenericTypeDefinition().Name);
                return baseName + "<" + string.Join(", ", type.GetGenericArguments().Select(TypeName)) + ">";
            }

            string? fullName = type.FullName;
            if (fullName != null && PrimitiveAliases.Contains(fullName))
            {
                return fullName switch
                {
                    "System.Boolean" => "bool",
                    "System.Byte" => "byte",
                    "System.SByte" => "sbyte",
                    "System.Char" => "char",
                    "System.Decimal" => "decimal",
                    "System.Double" => "double",
                    "System.Single" => "float",
                    "System.Int16" => "short",
                    "System.Int32" => "int",
                    "System.Int64" => "long",
                    "System.UInt16" => "ushort",
                    "System.UInt32" => "uint",
                    "System.UInt64" => "ulong",
                    "System.Object" => "object",
                    "System.String" => "string",
                    "System.Void" => "void",
                    _ => StripArity(type.Name)
                };
            }

            return StripArity(type.Name);
        }

        public static string ShortTypeName(Type type)
        {
            if (!type.IsGenericType) return StripArity(type.Name);
            Type definition = type.IsGenericTypeDefinition ? type : type.GetGenericTypeDefinition();
            string baseName = StripArity(definition.Name);
            return type.IsGenericTypeDefinition
                ? baseName + "<" + string.Join(", ", type.GetGenericArguments().Select(a => a.Name)) + ">"
                : baseName;
        }

        public static string StripArity(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int tick = name.IndexOf('`');
            return tick >= 0 ? name.Substring(0, tick) : name;
        }

        public static string DisplayType(Type type) => (type.FullName ?? type.Name).Replace('+', '.');

        public static string TypeKind(Type type)
            => type.IsEnum ? "enum" : type.IsInterface ? "interface" : type.IsValueType ? "struct" : "type";

        public static string MemberKind(MemberInfo member) => member switch
        {
            ConstructorInfo => "constructor",
            MethodInfo => "method",
            PropertyInfo => "property",
            FieldInfo => "field",
            EventInfo => "event",
            _ => "member"
        };

        public static string MemberDisplayName(MemberInfo member) => member is ConstructorInfo ? ".ctor" : member.Name;

        public static string StripAccessorPrefix(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name;
            foreach (string prefix in new[] { "get_", "set_", "add_", "remove_" })
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length > prefix.Length)
                    return name.Substring(prefix.Length);
            }
            return name;
        }

        public static ParameterInfo[] GetParameters(MemberInfo member)
            => member is MethodBase mb ? mb.GetParameters() : member is PropertyInfo prop ? prop.GetIndexParameters() : Array.Empty<ParameterInfo>();

        public static int GetParameterCount(MemberInfo member) => GetParameters(member).Length;

        public static string MemberKey(MemberInfo member)
        {
            var sb = new StringBuilder();
            sb.Append(MemberKind(member)).Append('|').Append(MemberDisplayName(member)).Append('|');
            foreach (ParameterInfo p in GetParameters(member))
                sb.Append(p.ParameterType.FullName ?? p.ParameterType.Name).Append(',');
            return sb.ToString();
        }

        public static string ShortCref(string cref)
        {
            string value = cref;
            int colon = value.IndexOf(':');
            if (colon >= 0 && colon < 3) value = value.Substring(colon + 1);
            int paren = value.IndexOf('(');
            if (paren >= 0) value = value.Substring(0, paren);
            int lastDot = value.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < value.Length - 1)
            {
                string tail = value.Substring(lastDot + 1);
                int tick = tail.IndexOf('`');
                value = tick >= 0 ? tail.Substring(0, tick) : tail;
            }
            return value;
        }

        public static string Truncate(string? value, int max)
            => string.IsNullOrEmpty(value) ? string.Empty : (value!.Length <= max ? value : value.Substring(0, Math.Max(0, max - 3)) + "...");

        public static string? GetObsolete(MemberInfo member)
        {
            try
            {
                foreach (CustomAttributeData attr in member.GetCustomAttributesData())
                {
                    if (attr.AttributeType.FullName == "System.ObsoleteAttribute")
                    {
                        if (attr.ConstructorArguments.Count > 0)
                        {
                            string? msg = attr.ConstructorArguments[0].Value as string;
                            return string.IsNullOrWhiteSpace(msg) ? "Obsolete" : msg;
                        }
                        return "Obsolete";
                    }
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("RevitApiCatalogFormatter", caughtEx); }
            return null;
        }
    }
}
