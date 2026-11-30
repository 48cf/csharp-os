using System.Runtime.CompilerServices;

namespace System;

#pragma warning disable CS0660, CS0661 // == without Equals and GetHashCode: System.Object has neither yet

/// <summary>
/// The base of every delegate type. A delegate is a function pointer plus the first argument it
/// gets: csosc compiles <c>new D(target, &amp;Method)</c> and <c>D.Invoke(...)</c>, which C#
/// declares without bodies, itself; this class only declares the layout they agree on.
/// </summary>
/// <remarks>
/// _methodPtr always takes _target first. For an instance method, that's `this` (a value
/// type's method gets the boxed value, through a stub that unboxes it); for a static method
/// closed over its first argument (an extension method as a delegate), that argument. For any
/// other static method, _target is null and _methodPtr is a stub that drops it.
/// </remarks>
public abstract unsafe class Delegate
{
    // csosc reads and writes these by name.
#pragma warning disable CS0649 // set by the code csosc compiles new D(...) to
    internal object _target;
    internal nint _methodPtr;
#pragma warning restore CS0649

    /// <summary>The object the method is called on; null for a static method (unless it's closed over its first argument).</summary>
    public object Target => _target;

    /// <summary>
    /// A delegate that calls a's methods, then b's: null if both are, the other one if either is.
    /// The two must be of the same delegate type.
    /// </summary>
    public static Delegate Combine(Delegate a, Delegate b)
    {
        if (a == null)
            return b;
        if (b == null)
            return a;
        if (RuntimeHelpers.GetMethodTable(a) != RuntimeHelpers.GetMethodTable(b))
            throw new ArgumentException("Delegates must be of the same type.");

        var first = (MulticastDelegate)a;
        var second = (MulticastDelegate)b;
        int count = first.InvocationCount + second.InvocationCount;
        var list = new Delegate[count];
        int next = first.CopyInvocationList(list, 0);
        second.CopyInvocationList(list, next);
        return first.WithInvocationList(list, count);
    }

    /// <summary>
    /// source without value's methods: the last place value's whole invocation list appears in
    /// source's is taken out. Null if nothing remains; source if value doesn't appear in it.
    /// </summary>
    public static Delegate Remove(Delegate source, Delegate value)
    {
        if (source == null)
            return null;
        if (value == null)
            return source;
        if (RuntimeHelpers.GetMethodTable(source) != RuntimeHelpers.GetMethodTable(value))
            throw new ArgumentException("Delegates must be of the same type.");

        var from = (MulticastDelegate)source;
        var remove = (MulticastDelegate)value;
        int sourceCount = from.InvocationCount;
        int removeCount = remove.InvocationCount;
        var sourceList = new Delegate[sourceCount];
        var removeList = new Delegate[removeCount];
        from.CopyInvocationList(sourceList, 0);
        remove.CopyInvocationList(removeList, 0);

        for (int start = sourceCount - removeCount; start >= 0; start--)
        {
            bool matches = true;
            for (int i = 0; i < removeCount && matches; i++)
                matches = SameMethod(sourceList[start + i], removeList[i]);
            if (!matches)
                continue;

            int count = sourceCount - removeCount;
            if (count == 0)
                return null;
            if (count == 1)
                return start == 0 ? sourceList[sourceCount - 1] : sourceList[0];
            var list = new Delegate[count];
            for (int i = 0; i < start; i++)
                list[i] = sourceList[i];
            for (int i = start + removeCount; i < sourceCount; i++)
                list[i - removeCount] = sourceList[i];
            return from.WithInvocationList(list, count);
        }
        return source;
    }

    /// <summary>Whether two delegates are of the same type and call the same methods, on the same targets, in the same order.</summary>
    public static bool operator ==(Delegate d1, Delegate d2)
    {
        if ((object)d1 == d2)
            return true;
        if ((object)d1 == null || (object)d2 == null)
            return false;
        if (RuntimeHelpers.GetMethodTable(d1) != RuntimeHelpers.GetMethodTable(d2))
            return false;

        var a = (MulticastDelegate)d1;
        var b = (MulticastDelegate)d2;
        if (a._invocationList == null && b._invocationList == null)
            return SameMethod(a, b);
        int count = a.InvocationCount;
        if (count != b.InvocationCount)
            return false;
        var listA = new Delegate[count];
        var listB = new Delegate[count];
        a.CopyInvocationList(listA, 0);
        b.CopyInvocationList(listB, 0);
        for (int i = 0; i < count; i++)
        {
            if (!SameMethod(listA[i], listB[i]))
                return false;
        }
        return true;
    }

    public static bool operator !=(Delegate d1, Delegate d2) => !(d1 == d2);

    /// <summary>Whether two delegates that call one method each call the same one on the same target.</summary>
    private static bool SameMethod(Delegate a, Delegate b) => a._methodPtr == b._methodPtr && a._target == b._target;
}

/// <summary>
/// The base of every delegate type C# declares: a delegate that can call several methods, one
/// after another (what += on a delegate makes). Invoke returns what the last one returns.
/// </summary>
public abstract class MulticastDelegate : Delegate
{
    // csosc's Invoke reads these by name: when _invocationList isn't null, it calls the first
    // _invocationCount delegates in it (each calling one method) instead of _methodPtr.
#pragma warning disable CS0649
    internal Delegate[] _invocationList;
    internal int _invocationCount;
#pragma warning restore CS0649

    internal int InvocationCount => _invocationList == null ? 1 : _invocationCount;

    /// <summary>Copies the delegates this one calls into list from index on; returns the index after them.</summary>
    internal int CopyInvocationList(Delegate[] list, int index)
    {
        if (_invocationList == null)
        {
            list[index] = this;
            return index + 1;
        }
        for (int i = 0; i < _invocationCount; i++)
            list[index + i] = _invocationList[i];
        return index + _invocationCount;
    }

    /// <summary>A delegate of this one's type that calls the first count delegates in list.</summary>
    internal Delegate WithInvocationList(Delegate[] list, int count)
    {
        var result = (MulticastDelegate)MemberwiseClone();
        result._invocationList = list;
        result._invocationCount = count;
        return result;
    }
}
