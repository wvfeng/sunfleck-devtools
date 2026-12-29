using Microsoft.CodeAnalysis;

namespace Sunfleck.Development;

internal sealed partial class RoslynSymbols
{
    internal static ITypeSymbol Underlying(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0] : type;

    internal static bool IsDynamic(ITypeSymbol type) => type.SpecialType == SpecialType.System_Object ||
        type.TypeKind is TypeKind.Dynamic or TypeKind.Error ||
        type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() is "Sunfleck.PropertyModel" or "System.Dynamic.ExpandoObject";

    internal static bool IsEnumerable(ITypeSymbol type) => type.SpecialType != SpecialType.System_String && !IsDynamic(type) &&
        (type.SpecialType == SpecialType.System_Collections_IEnumerable || type.AllInterfaces.Any(i =>
            i.SpecialType == SpecialType.System_Collections_IEnumerable));

    internal static bool Traversable(LanguageSymbol member) =>
        member.ClrSymbol is { } type && (member.ValueType == "model" || IsDynamic(type) ||
            Underlying(type) is INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None or SpecialType.System_DateTime });

    internal static IEnumerable<string> Contracts(ITypeSymbol element)
    {
        for (var current = element.BaseType; current is not null; current = current.BaseType)
        {
            yield return ClrTypeName(current);
        }
        foreach (var contract in element.AllInterfaces)
        {
            yield return ClrTypeName(contract);
        }
    }

    internal static bool FixedSelection(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol) { return true; }
        if (type.TypeKind == TypeKind.Class &&
            !type.AllInterfaces.Any(i => i.ToDisplayString() == "System.Collections.IList")) { return true; }
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            if (current.OriginalDefinition.ToDisplayString() is "System.Collections.ObjectModel.ReadOnlyCollection<T>"
                or "System.Collections.ObjectModel.ReadOnlyObservableCollection<T>") { return true; }
        }
        return false;
    }

    // Prefer the dictionary contract to IEnumerable<KeyValuePair<TKey,TValue>>.
    // Indexing the former produces TValue, enumerating the latter produces a row.
    internal static ITypeSymbol? IndexedType(ITypeSymbol type, out bool writable, out bool integerKey)
    {
        writable = true;
        integerKey = true;
        if (type is IArrayTypeSymbol array) { return array.ElementType; }
        INamedTypeSymbol? list = null, dictionary = null;
        foreach (var candidate in type.AllInterfaces.Cast<ITypeSymbol>().Prepend(type).OfType<INamedTypeSymbol>())
        {
            switch (candidate.OriginalDefinition.ToDisplayString())
            {
                case "System.Collections.Generic.IDictionary<TKey, TValue>":
                    dictionary = candidate;
                    break;
                case "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>":
                    dictionary ??= candidate;
                    break;
                case "System.Collections.Generic.IList<T>":
                    list = candidate;
                    break;
                case "System.Collections.Generic.IReadOnlyList<T>":
                    list ??= candidate;
                    break;
            }
        }
        if (dictionary is not null)
        {
            integerKey = false;
            writable = dictionary.Name == "IDictionary";
            return dictionary.TypeArguments[1];
        }
        writable = list?.Name == "IList" && !FixedSelection(type);
        return list?.TypeArguments[0];
    }

    internal LanguageSymbol[] Children(LanguageSymbol member)
    {
        if (member.ClrSymbol is not { } declared || IsDynamic(declared)) { return []; }
        if (member.ItemModel is not null && compilations?.FirstOrDefault() is { } compilation)
        {
            LanguageSymbol ReadOnly(string name, SpecialType kind = SpecialType.System_Int32)
                => DescribeProperty(compilation.GetSpecialType(kind), name, member.Type!, member.Source, false, name)
                    with { SyntheticLocation = true };
            List<LanguageSymbol> properties =
            [
                ReadOnly("Count"), ReadOnly("Revision"), ReadOnly("CurrentPosition"),
                ReadOnly("IsCurrentBeforeFirst", SpecialType.System_Boolean), ReadOnly("IsCurrentAfterLast", SpecialType.System_Boolean),
                CurrentItem(member) ?? ReadOnly("CurrentItem", SpecialType.System_Object)
            ];
            if (declared is IArrayTypeSymbol)
            {
                properties.AddRange([ReadOnly("Length"), ReadOnly("LongLength", SpecialType.System_Int64), ReadOnly("Rank")]);
            }
            return properties.ToArray();
        }
        if (Underlying(declared) is not INamedTypeSymbol type) { return []; }
        return Properties(type, member.Source).ToArray();
    }

    // A scalar row is a snapshot. For an ordinary struct the synthetic
    // Value is the row itself. Dictionary rows expose the actual Key/Value.
    internal IEnumerable<LanguageSymbol> RowMembers(LanguageSymbol collection)
    {
        if (collection.ClrSymbol is not { } declared || CollectionElement(declared) is not INamedTypeSymbol
            { TypeKind: TypeKind.Struct } element || element.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            yield break;
        }
        bool pair = element.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.KeyValuePair<TKey, TValue>"
            or "System.Collections.DictionaryEntry";
        foreach (var member in Properties(element, collection.Source))
        {
            if (pair || member.Name != "Value") { yield return member; }
        }
    }

    private static LanguageSymbol? CurrentItem(LanguageSymbol collection)
    {
        if (collection.ClrSymbol is not { } type || CollectionElement(type) is not { } element) { return null; }
        return DescribeProperty(element, "CurrentItem", collection.Type!, collection.Source, false, "CurrentItem")
            with { SyntheticLocation = true };
    }

    // false means the rest of this path depends on a runtime-only type.
    // A known receiver and a missing property is a definite spelling error.
    internal bool TryResolvePath(IEnumerable<LanguageSymbol> roots, LanguageSymbol? rootType, string path, out LanguageSymbol? leaf)
    {
        leaf = null;
        var candidates = roots;
        foreach (var segment in BindingPath.Parse(path))
        {
            if (leaf is not null)
            {
                if (leaf.ClrSymbol is not { } owner || IsDynamic(owner)) { return false; }
                candidates = Children(leaf);
                if (!candidates.Any() && !owner.Locations.Any(l => l.IsInSource) && leaf.ValueType == "model")
                {
                    return false;
                }
            }
            leaf = segment.Start == 0 && segment.Name.Length == 0 && segment.Current ? rootType :
                candidates.FirstOrDefault(m => m.Name == segment.Name);
            if (leaf is null) { return true; }
            foreach (var key in segment.Keys)
            {
                if (leaf.ClrSymbol is not { } type || IsDynamic(type)) { return false; }
                var child = IndexedType(type, out bool writable, out bool integerKey);
                if (child is null || integerKey && !int.TryParse(key, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    leaf = null;
                    return !IsEnumerable(type) || child is not null;
                }
                leaf = DescribeProperty(child, segment.Name, leaf.Owner, leaf.Source, writable, path);
            }
            if (segment.Current)
            {
                if (leaf.ClrSymbol is not { } type || IsDynamic(type) || IsEnumerable(type) && CollectionElement(type) is null)
                {
                    return false;
                }
                leaf = CurrentItem(leaf);
                if (leaf is null) { return true; }
            }
        }
        return true;
    }
}
