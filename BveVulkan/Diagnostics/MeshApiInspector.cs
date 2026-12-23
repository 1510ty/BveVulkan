
using System;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace BveVulkan.Diagnostics
{
    internal static class MeshApiInspector
    {
        private const BindingFlags Flags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;

        public static string Describe(object mesh)
        {
            if (mesh == null)
                throw new ArgumentNullException(nameof(mesh));

            Type runtimeType = mesh.GetType();

            StringBuilder sb = new StringBuilder();

            sb.AppendLine("===== Mesh Runtime API =====");
            sb.AppendLine(
                "Runtime Type: " + runtimeType.FullName
            );
            sb.AppendLine(
                "Assembly: " + runtimeType.Assembly.FullName
            );

            sb.AppendLine();
            sb.AppendLine("===== Interfaces =====");

            foreach (Type iface in runtimeType.GetInterfaces())
                sb.AppendLine(iface.FullName);

            for (
                Type type = runtimeType;
                type != null && type != typeof(object);
                type = type.BaseType
            )
            {
                sb.AppendLine();
                sb.AppendLine(
                    "===== Type: " + type.FullName + " ====="
                );

                AppendProperties(sb, type);
                AppendMethods(sb, type);
                AppendFields(sb, type);
            }

            return sb.ToString();
        }

        private static void AppendProperties(
            StringBuilder sb,
            Type type)
        {
            sb.AppendLine();
            sb.AppendLine("[Properties]");

            foreach (PropertyInfo property in type.GetProperties(Flags))
            {
                MethodInfo getter = property.GetGetMethod(true);
                MethodInfo setter = property.GetSetMethod(true);

                sb.Append("  ");
                sb.Append(FormatType(property.PropertyType));
                sb.Append(" ");
                sb.Append(property.Name);

                ParameterInfo[] indexParameters =
                    property.GetIndexParameters();

                if (indexParameters.Length > 0)
                {
                    sb.Append("[");

                    for (int i = 0; i < indexParameters.Length; i++)
                    {
                        if (i > 0)
                            sb.Append(", ");

                        sb.Append(
                            FormatType(
                                indexParameters[i].ParameterType
                            )
                        );
                    }

                    sb.Append("]");
                }

                sb.Append(" { ");

                if (getter != null)
                    sb.Append("get ");

                if (setter != null)
                    sb.Append("set ");

                sb.AppendLine("}");
            }
        }

        private static void AppendMethods(
            StringBuilder sb,
            Type type)
        {
            sb.AppendLine();
            sb.AppendLine("[Methods]");

            foreach (MethodInfo method in type.GetMethods(Flags))
            {
                if (method.IsSpecialName)
                    continue;

                sb.Append("  ");
                sb.Append(FormatType(method.ReturnType));
                sb.Append(" ");
                sb.Append(method.Name);
                sb.Append("(");

                ParameterInfo[] parameters =
                    method.GetParameters();

                for (int i = 0; i < parameters.Length; i++)
                {
                    if (i > 0)
                        sb.Append(", ");

                    ParameterInfo parameter = parameters[i];

                    if (parameter.IsOut)
                        sb.Append("out ");
                    else if (parameter.ParameterType.IsByRef)
                        sb.Append("ref ");

                    Type parameterType =
                        parameter.ParameterType.IsByRef
                            ? parameter.ParameterType.GetElementType()
                            : parameter.ParameterType;

                    sb.Append(FormatType(parameterType));
                    sb.Append(" ");
                    sb.Append(parameter.Name);
                }

                sb.AppendLine(")");
            }
        }

        private static void AppendFields(
            StringBuilder sb,
            Type type)
        {
            sb.AppendLine();
            sb.AppendLine("[Fields]");

            foreach (FieldInfo field in type.GetFields(Flags))
            {
                sb.Append("  ");
                sb.Append(FormatType(field.FieldType));
                sb.Append(" ");
                sb.AppendLine(field.Name);
            }
        }

        private static string FormatType(Type type)
        {
            if (type == null)
                return "<null>";

            if (type.IsByRef)
                return FormatType(type.GetElementType()) + "&";

            if (type.IsArray)
                return FormatType(type.GetElementType()) + "[]";

            return type.FullName ?? type.Name;
        }
        
        
public static string DescribeMeshInstance(
    object mesh,
    int meshIndex)
{
    if (mesh == null)
        throw new ArgumentNullException(nameof(mesh));

    StringBuilder sb = new StringBuilder();

    sb.AppendLine();
    sb.AppendLine($"===== Mesh Instance {meshIndex} =====");

    AppendRuntimeArray(
        sb,
        mesh,
        "GetAttributeTable",
        "Attribute Table");

    AppendRuntimeArray(
        sb,
        mesh,
        "GetMaterials",
        "Mesh Materials");

    return sb.ToString();
}

private static void AppendRuntimeArray(
    StringBuilder sb,
    object instance,
    string methodName,
    string sectionName)
{
    sb.AppendLine();
    sb.AppendLine($"[{sectionName}]");

    try
    {
        MethodInfo method = null;

        for (Type type = instance.GetType();
             type != null;
             type = type.BaseType)
        {
            foreach (MethodInfo candidate in type.GetMethods(Flags))
            {
                if (candidate.Name == methodName &&
                    candidate.GetParameters().Length == 0)
                {
                    method = candidate;
                    break;
                }
            }

            if (method != null)
                break;
        }

        if (method == null)
        {
            sb.AppendLine("Method not found.");
            return;
        }

        object result = method.Invoke(instance, null);
        Array entries = result as Array;

        if (entries == null)
        {
            sb.AppendLine("Result is not an array.");
            return;
        }

        sb.AppendLine($"Count: {entries.Length}");

        for (int i = 0; i < entries.Length; i++)
        {
            object entry = entries.GetValue(i);

            sb.AppendLine();
            sb.AppendLine($"Entry[{i}]");

            if (entry == null)
            {
                sb.AppendLine("  <null>");
                continue;
            }

            AppendRuntimeMembers(sb, entry, "  ");
        }
    }
    catch (Exception ex)
    {
        sb.AppendLine("Inspection failed:");
        sb.AppendLine(ex.ToString());
    }
}

private static void AppendRuntimeMembers(
    StringBuilder sb,
    object instance,
    string indent)
{
    for (Type type = instance.GetType();
         type != null && type != typeof(object);
         type = type.BaseType)
    {
        foreach (PropertyInfo property in type.GetProperties(Flags))
        {
            if (!property.CanRead ||
                property.GetIndexParameters().Length != 0)
                continue;

            object value;

            try
            {
                value = property.GetValue(instance, null);
            }
            catch (Exception ex)
            {
                sb.AppendLine(
                    $"{indent}{property.Name}: " +
                    $"<read failed: {ex.GetType().Name}>");
                continue;
            }

            AppendRuntimeValue(
                sb,
                property.Name,
                value,
                indent);
        }

        foreach (FieldInfo field in type.GetFields(Flags))
        {
            object value;

            try
            {
                value = field.GetValue(instance);
            }
            catch (Exception ex)
            {
                sb.AppendLine(
                    $"{indent}{field.Name}: " +
                    $"<read failed: {ex.GetType().Name}>");
                continue;
            }

            AppendRuntimeValue(
                sb,
                field.Name,
                value,
                indent);
        }
    }
}

private static void AppendRuntimeValue(
    StringBuilder sb,
    string name,
    object value,
    string indent)
{
    if (value == null)
    {
        sb.AppendLine($"{indent}{name}: <null>");
        return;
    }

    string formatted;

    if (value is IFormattable formattable)
    {
        formatted = formattable.ToString(
            null,
            CultureInfo.InvariantCulture);
    }
    else
    {
        formatted = value.ToString();
    }

    sb.AppendLine(
        $"{indent}{name}: {formatted}");
}

    }
}
