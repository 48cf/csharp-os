using System.Collections.Generic;

namespace Csos.Acpi;

/// <summary>
/// A named object in ACPI's namespace: a 4-character name (a NameSeg, padded with '_'), its
/// parent, its children in the order they were made, and the object it names.
/// </summary>
public sealed class AcpiNode
{
    private readonly List<AcpiNode> _children = new();
    private readonly Dictionary<uint, AcpiNode> _byName = new();

    internal AcpiNode(uint name, AcpiNode parent, AmlObject value)
    {
        Name = name;
        Parent = parent;
        Object = value;
    }

    /// <summary>The NameSeg's four characters, little-endian: "_SB_" is 0x5F42535F.</summary>
    public uint Name { get; }

    public string NameText => AcpiNamespace.SegmentText(Name);

    /// <summary>The scope it's in; null for the root.</summary>
    public AcpiNode Parent { get; private set; }

    /// <summary>What it names. Storing to a named integer, string or buffer may replace it.</summary>
    public AmlObject Object { get; internal set; }

    /// <summary>For an Alias, the node it's another name of (lookups go there instead).</summary>
    internal AcpiNode AliasOf { get; set; }

    public IReadOnlyList<AcpiNode> Children => _children;

    /// <summary>"\_SB_.PCI0.ISA_": its absolute path.</summary>
    public string Path
    {
        get
        {
            if (Parent == null)
                return "\\";
            if (Parent.Parent == null)
                return "\\" + NameText;
            return Parent.Path + "." + NameText;
        }
    }

    /// <summary>The child with the name ("_HID" or "HID", which is padded); null if there's none.</summary>
    public AcpiNode Child(string name) => Child(AcpiNamespace.Segment(name));

    public AcpiNode Child(uint name) => _byName.TryGetValue(name, out var child) ? child : null;

    internal AcpiNode AddChild(uint name, AmlObject value)
    {
        var child = new AcpiNode(name, this, value);
        _children.Add(child);
        _byName[name] = child;
        return child;
    }

    internal void Remove()
    {
        if (Parent == null)
            return;
        Parent._children.Remove(this);
        Parent._byName.Remove(Name);
        Parent = null;
    }

    public override string ToString() => Path;
}

/// <summary>
/// A NameString from AML: absolute (from the root, '\'), or relative to the current scope, maybe
/// after some parent prefixes ('^'); then its NameSegs.
/// </summary>
internal readonly struct AmlName(bool absolute, int parentPrefixes, uint[] segments)
{
    public bool Absolute { get; } = absolute;
    public int ParentPrefixes { get; } = parentPrefixes;
    public uint[] Segments { get; } = segments;

    /// <summary>A single NameSeg with no prefix: found by searching up from the scope, not only in it.</summary>
    public bool SearchesParents => !Absolute && ParentPrefixes == 0 && Segments.Length == 1;

    public override string ToString()
    {
        string text = Absolute ? "\\" : new string('^', ParentPrefixes);
        if (Segments == null)
            return text;
        var names = new string[Segments.Length];
        for (int i = 0; i < names.Length; i++)
            names[i] = AcpiNamespace.SegmentText(Segments[i]);
        return text + string.Join(".", names);
    }
}

/// <summary>ACPI's namespace: its root, and finding names in it.</summary>
public sealed class AcpiNamespace
{
    public AcpiNamespace()
    {
        Root = new AcpiNode(Segment("____"), null, new AmlScope());
    }

    public AcpiNode Root { get; }

    /// <summary>The node at the path ("\_SB.PCI0._CRS", or relative to the root without the '\'); null if there's none.</summary>
    public AcpiNode Find(string path) => Resolve(Root, Parse(path));

    /// <summary>The node at the path, relative to the node (with ACPI's search rules for single names: searching up the parents).</summary>
    public static AcpiNode Find(AcpiNode scope, string path) => Resolve(scope, Parse(path));

    /// <summary>Every node below the node (not the node itself), parents before children, in the order they were made.</summary>
    public static void Walk(AcpiNode node, System.Action<AcpiNode> visit)
    {
        // By index: visiting may evaluate methods, which may make (and remove) temporary nodes.
        for (int i = 0; i < node.Children.Count; i++)
        {
            var child = node.Children[i];
            visit(child);
            Walk(child, visit);
        }
    }

    internal static AcpiNode Resolve(AcpiNode scope, AmlName name)
    {
        if (name.Absolute)
        {
            while (scope.Parent != null)
                scope = scope.Parent;
        }
        for (int i = 0; i < name.ParentPrefixes; i++)
        {
            scope = scope.Parent;
            if (scope == null)
                return null;
        }
        if (name.Segments.Length == 0)
            return scope;
        if (name.SearchesParents)
        {
            for (var s = scope; s != null; s = s.Parent)
            {
                var found = s.Child(name.Segments[0]);
                if (found != null)
                    return Unalias(found);
            }
            return null;
        }
        var node = scope;
        foreach (uint segment in name.Segments)
        {
            node = node.Child(segment);
            if (node == null)
                return null;
            node = Unalias(node);
        }
        return node;
    }

    internal static AcpiNode Unalias(AcpiNode node)
    {
        // An alias of an alias: bounded, in case they loop.
        for (int i = 0; i < 16 && node.AliasOf != null; i++)
            node = node.AliasOf;
        return node;
    }

    /// <summary>A path as AML would have it: "\_SB.PCI0", "^^FOO", "_STA".</summary>
    internal static AmlName Parse(string path)
    {
        int i = 0;
        bool absolute = false;
        int parents = 0;
        if (i < path.Length && path[i] == '\\')
        {
            absolute = true;
            i++;
        }
        while (i < path.Length && path[i] == '^')
        {
            parents++;
            i++;
        }
        var segments = new List<uint>();
        if (i < path.Length)
        {
            foreach (string part in path.Substring(i).Split('.'))
                segments.Add(Segment(part));
        }
        return new AmlName(absolute, parents, segments.ToArray());
    }

    /// <summary>A NameSeg from its text, padded with '_' to four characters.</summary>
    public static uint Segment(string name)
    {
        uint value = 0;
        for (int i = 0; i < 4; i++)
        {
            char c = i < name.Length ? name[i] : '_';
            value |= (uint)(byte)c << (i * 8);
        }
        return value;
    }

    public static string SegmentText(uint segment) =>
        new string(new[] { (char)(segment & 0xFF), (char)((segment >> 8) & 0xFF), (char)((segment >> 16) & 0xFF), (char)(segment >> 24) });
}
