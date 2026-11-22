using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using AssetsTools.NET;

namespace AssetBundleModifier;

public abstract record FieldPathSegment;

public sealed record MemberSegment(string SerializedName) : FieldPathSegment;

public sealed record IndexSegment(int Index) : FieldPathSegment;

/// <summary>
/// Compiled representation of a path through a Unity serialized object tree, built from C# member/index expressions.
/// </summary>
public sealed class FieldPath : IEquatable<FieldPath>
{
    private static readonly Dictionary<(string TypeFullName, string MemberName), string> UnityPropertyMap = new()
    {
        [("UnityEngine.Object", "name")] = "m_Name",
        [("UnityEngine.RectTransform", "sizeDelta")] = "m_SizeDelta",
        [("UnityEngine.RectTransform", "anchoredPosition")] = "m_AnchoredPosition",
        [("UnityEngine.RectTransform", "anchorMin")] = "m_AnchorMin",
        [("UnityEngine.RectTransform", "anchorMax")] = "m_AnchorMax",
        [("UnityEngine.RectTransform", "pivot")] = "m_Pivot",
        [("UnityEngine.Transform", "localRotation")] = "m_LocalRotation",
        [("UnityEngine.Transform", "localPosition")] = "m_LocalPosition",
        [("UnityEngine.Transform", "localScale")] = "m_LocalScale",
        [("TMPro.TMP_Text", "text")] = "m_text",
        [("UnityEngine.UI.Text", "text")] = "m_Text",
    };

    public static FieldPath Empty { get; } = new(Array.Empty<FieldPathSegment>());

    public IReadOnlyList<FieldPathSegment> Segments { get; }

    public FieldPath(IReadOnlyList<FieldPathSegment> segments)
    {
        Segments = segments ?? throw new ArgumentNullException(nameof(segments));
    }

    public bool IsEmpty => Segments.Count == 0;

    public FieldPath Append(FieldPath other)
    {
        if (other == null) throw new ArgumentNullException(nameof(other));
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        var combined = new FieldPathSegment[Segments.Count + other.Segments.Count];
        for (int i = 0; i < Segments.Count; i++) combined[i] = Segments[i];
        for (int i = 0; i < other.Segments.Count; i++) combined[Segments.Count + i] = other.Segments[i];
        return new FieldPath(combined);
    }

    public FieldPath AppendIndex(int index)
    {
        var combined = new FieldPathSegment[Segments.Count + 1];
        for (int i = 0; i < Segments.Count; i++) combined[i] = Segments[i];
        combined[Segments.Count] = new IndexSegment(index);
        return new FieldPath(combined);
    }

    public string ToDisplayPath()
    {
        if (Segments.Count == 0) return "<self>";
        var sb = new StringBuilder();
        foreach (FieldPathSegment seg in Segments)
        {
            switch (seg)
            {
                case MemberSegment m:
                    if (sb.Length > 0) sb.Append('.');
                    sb.Append(m.SerializedName);
                    break;
                case IndexSegment idx:
                    sb.Append('[').Append(idx.Index).Append(']');
                    break;
            }
        }
        return sb.ToString();
    }

    public string ToDotPath()
    {
        if (Segments.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        foreach (FieldPathSegment seg in Segments)
        {
            switch (seg)
            {
                case MemberSegment m:
                    if (sb.Length > 0) sb.Append('.');
                    sb.Append(m.SerializedName);
                    break;
                case IndexSegment idx:
                    if (sb.Length > 0) sb.Append('.');
                    sb.Append("Array.").Append(idx.Index);
                    break;
            }
        }
        return sb.ToString();
    }

    public override string ToString() => ToDisplayPath();

    public bool Equals(FieldPath? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (Segments.Count != other.Segments.Count) return false;
        for (int i = 0; i < Segments.Count; i++)
        {
            if (!Segments[i].Equals(other.Segments[i])) return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is FieldPath other && Equals(other);

    public override int GetHashCode()
    {
        int hash = 17;
        foreach (FieldPathSegment seg in Segments)
            hash = unchecked(hash * 31 + seg.GetHashCode());
        return hash;
    }

    public static FieldPath FromExpression<TRoot, TField>(Expression<Func<TRoot, TField>> selector)
    {
        if (selector == null) throw new ArgumentNullException(nameof(selector));
        if (selector.Parameters.Count != 1)
            throw new ArgumentException("Field selector must take exactly one parameter.", nameof(selector));

        ParameterExpression rootParam = selector.Parameters[0];
        var reversed = new List<FieldPathSegment>();
        Expression? current = UnwrapConvert(selector.Body);

        while (current != null && current != rootParam)
        {
            switch (current)
            {
                case MemberExpression me:
                    if (me.Expression == null)
                        throw new ArgumentException($"Static member '{me.Member.Name}' is not part of '{rootParam.Type.Name}'.", nameof(selector));

                    reversed.Add(new MemberSegment(ResolveSerializedMemberName(me.Member)));
                    current = UnwrapConvert(me.Expression);
                    break;

                case BinaryExpression { NodeType: ExpressionType.ArrayIndex } be:
                    int arrayIdx = EvaluateIndex(be.Right, rootParam, selector);
                    reversed.Add(new IndexSegment(arrayIdx));
                    current = UnwrapConvert(be.Left);
                    break;

                case MethodCallExpression mc when mc.Method.Name == "get_Item" && mc.Object != null && mc.Arguments.Count == 1:
                    int itemIdx = EvaluateIndex(mc.Arguments[0], rootParam, selector);
                    reversed.Add(new IndexSegment(itemIdx));
                    current = UnwrapConvert(mc.Object);
                    break;

                case MethodCallExpression mc when mc.Method.DeclaringType == typeof(Enumerable)
                                                 && mc.Method.Name == nameof(Enumerable.ElementAt)
                                                 && mc.Arguments.Count == 2:
                    int enumIdx = EvaluateIndex(mc.Arguments[1], rootParam, selector);
                    reversed.Add(new IndexSegment(enumIdx));
                    current = UnwrapConvert(mc.Arguments[0]);
                    break;

                default:
                    throw new ArgumentException(
                        $"Unsupported expression '{current}' in field selector '{selector}'. Only member access and integer array/list indexing are supported.",
                        nameof(selector));
            }
        }

        if (current != rootParam)
            throw new ArgumentException($"Selector '{selector}' must start from parameter '{rootParam.Name}'.", nameof(selector));

        reversed.Reverse();
        return new FieldPath(reversed);
    }

    public static AssetTypeValueField Navigate(AssetTypeValueField root, FieldPath path)
    {
        if (root == null) throw new ArgumentNullException(nameof(root));
        if (path == null) throw new ArgumentNullException(nameof(path));

        AssetTypeValueField current = root;
        foreach (FieldPathSegment segment in path.Segments)
        {
            switch (segment)
            {
                case MemberSegment member:
                    AssetTypeValueField parent = current;
                    current = parent[member.SerializedName];
                    if (current.IsDummy)
                    {
                        string available = string.Join(", ", parent.Children.Take(32).Select(c => c.TemplateField.Name));
                        throw new ModPatchException(
                            $"Field '{member.SerializedName}' in path '{path.ToDisplayPath()}' does not exist. Available fields: [{available}].");
                    }
                    break;

                case IndexSegment index:
                    AssetTypeValueField arrayField = UnwrapArray(current, path.ToDisplayPath());
                    if (index.Index < 0 || index.Index >= arrayField.Children.Count)
                    {
                        throw new ModPatchException(
                            $"Index {index.Index} is out of range for '{path.ToDisplayPath()}' ({arrayField.Children.Count} element(s)).");
                    }
                    current = arrayField.Children[index.Index];
                    break;
            }
        }

        return current;
    }

    public static AssetTypeValueField Navigate(AssetTypeValueField root, string dotPath)
    {
        if (root == null) throw new ArgumentNullException(nameof(root));
        if (string.IsNullOrEmpty(dotPath)) return root;

        AssetTypeValueField current = root;
        foreach (string part in dotPath.Split('.'))
        {
            if (int.TryParse(part, out int index))
            {
                AssetTypeValueField arrayField = current;
                if (!arrayField["Array"].IsDummy)
                    arrayField = arrayField["Array"];

                if (index < 0 || index >= arrayField.Children.Count)
                    throw new ModPatchException($"Index {index} is out of range in '{dotPath}' ({arrayField.Children.Count} element(s)).");
                current = arrayField.Children[index];
            }
            else
            {
                AssetTypeValueField parent = current;
                current = parent[part];
                if (current.IsDummy)
                {
                    string available = string.Join(", ", parent.Children.Take(32).Select(c => c.TemplateField.Name));
                    throw new ModPatchException($"Field '{part}' (in '{dotPath}') does not exist. Available fields: [{available}].");
                }
            }
        }
        return current;
    }

    public static AssetTypeValueField UnwrapArray(AssetTypeValueField field, string displayPath)
    {
        if (field.IsDummy)
            throw new ModPatchException($"Array field '{displayPath}' does not exist.");

        AssetTypeValueField arrayChild = field["Array"];
        if (!arrayChild.IsDummy)
            return arrayChild;

        if (field.TemplateField.IsArray)
            return field;

        string available = string.Join(", ", field.Children.Take(20).Select(c => c.TemplateField.Name));
        throw new ModPatchException($"Field '{displayPath}' is not an array or list (type: {field.TemplateField.Type}, children: [{available}]).");
    }

    internal static string ResolveSerializedMemberName(MemberInfo member)
    {
        UnityFieldAttribute? attr = member.GetCustomAttribute<UnityFieldAttribute>(inherit: true);
        if (attr != null)
            return attr.SerializedName;

        for (Type? t = member.DeclaringType; t != null; t = t.BaseType)
        {
            if (t.FullName != null && UnityPropertyMap.TryGetValue((t.FullName, member.Name), out string mapped))
                return mapped;
        }

        return member.Name;
    }

    private static Expression? UnwrapConvert(Expression? expr)
    {
        while (expr is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } u)
            expr = u.Operand;
        return expr;
    }

    private static int EvaluateIndex(Expression indexExpr, ParameterExpression forbiddenParam, LambdaExpression rootSelector)
    {
        if (ContainsParameter(indexExpr, forbiddenParam))
        {
            throw new ArgumentException(
                $"Index expression '{indexExpr}' in '{rootSelector}' cannot reference the asset parameter '{forbiddenParam.Name}'.",
                nameof(rootSelector));
        }

        if (TryEvaluateFast(indexExpr, out object? rawValue))
            return Convert.ToInt32(rawValue);

        Func<int> compiled = Expression.Lambda<Func<int>>(Expression.Convert(indexExpr, typeof(int))).Compile();
        return compiled();
    }

    private static bool TryEvaluateFast(Expression expr, out object? value)
    {
        switch (expr)
        {
            case ConstantExpression c:
                value = c.Value;
                return true;

            case MemberExpression m:
                object? target = null;
                if (m.Expression != null && !TryEvaluateFast(m.Expression, out target))
                {
                    value = null;
                    return false;
                }
                if (m.Member is FieldInfo fi)
                {
                    value = fi.GetValue(target);
                    return true;
                }
                if (m.Member is PropertyInfo pi && pi.GetIndexParameters().Length == 0)
                {
                    value = pi.GetValue(target, null);
                    return true;
                }
                value = null;
                return false;

            case UnaryExpression u when u.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked:
                if (TryEvaluateFast(u.Operand, out object? inner))
                {
                    value = Convert.ToInt32(inner);
                    return true;
                }
                value = null;
                return false;

            default:
                value = null;
                return false;
        }
    }

    private static bool ContainsParameter(Expression expr, ParameterExpression param)
    {
        var finder = new ParameterFinder(param);
        finder.Visit(expr);
        return finder.Found;
    }

    private sealed class ParameterFinder : ExpressionVisitor
    {
        private readonly ParameterExpression target;
        public bool Found { get; private set; }

        public ParameterFinder(ParameterExpression target) => this.target = target;

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == target) Found = true;
            return base.VisitParameter(node);
        }
    }
}
