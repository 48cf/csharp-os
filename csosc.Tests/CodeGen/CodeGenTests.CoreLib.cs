namespace Csosc.Tests.CodeGen;

/// <summary>The core library: strings, formatting, object members, collections and spans.</summary>
public partial class CodeGenTests
{
    /// <summary>Runs checks, each a bool: the program returns the number of the first one that fails (from 1), or 0.</summary>
    private static void AssertChecks(string checks, string declarations = "") => AssertReturns(0, $$"""
        static int Run()
        {
            bool[] checks = [
        {{checks}}
            ];
            for (int i = 0; i < checks.Length; i++)
            {
                if (!checks[i])
                    return i + 1;
            }
            return 0;
        }
        {{declarations}}
        """);

    [Fact]
    public void StringConcatenationAndComparison() => AssertChecks("""
        "a" + "b" == "ab",
        "x" + 1 + 'c' + true == "x1cTrue",
        string.Concat("a", "b", "c", "d") == "abcd",
        string.Concat(new[] { "1", null, "2" }) == "12",
        (string)null + "z" == "z",
        "abc" != "abd",
        "abc".Equals((object)"abc"),
        "abc".GetHashCode() == ("a" + "bc").GetHashCode(),
        string.CompareOrdinal("a", "b") < 0 && string.CompareOrdinal("b", "a") > 0 && "ab".CompareTo("ab") == 0,
        string.Join(", ", "x", "y", "z") == "x, y, z",
        new string('-', 3) == "---",
        new string(new[] { 'h', 'i' }) == "hi",
        """);

    [Fact]
    public void StringMethods() => AssertChecks("""
        "hello".Substring(1, 3) == "ell" && "hello".Substring(2) == "llo",
        "hello".IndexOf('l') == 2 && "hello".LastIndexOf('l') == 3 && "hello".IndexOf("lo") == 3 && "hello".IndexOf('z') == -1,
        "hello".StartsWith("he") && "hello".EndsWith("lo") && !"hello".StartsWith("lo") && "hello".Contains("ell"),
        "a.b.c".Replace('.', '/') == "a/b/c" && "aXXbXX".Replace("XX", "-") == "a-b-",
        "MiXeD".ToUpperInvariant() == "MIXED" && "MiXeD".ToLowerInvariant() == "mixed",
        "  x y  ".Trim() == "x y" && "  x".TrimStart() == "x" && "x  ".TrimEnd() == "x",
        "5".PadLeft(3, '0') == "005" && "5".PadRight(2) == "5 ",
        "a,b,,c".Split(',').Length == 4 && "a,b,,c".Split(',')[3] == "c" && "a,b,,c".Split(',')[2] == "",
        string.IsNullOrEmpty("") && string.IsNullOrEmpty(null) && !string.IsNullOrEmpty(" ") && string.IsNullOrWhiteSpace(" \t"),
        "abc"[1] == 'b' && "abc".ToCharArray().Length == 3,
        """);

    [Fact]
    public void MathMinMaxAndClamp() => AssertChecks("""
        System.Math.Min(3, -4) == -4 && System.Math.Max(3, -4) == 3 && System.Math.Min(7u, 9u) == 7u && System.Math.Max(1L << 40, 5L) == 1L << 40,
        System.Math.Min((byte)200, (byte)100) == 100 && System.Math.Max((short)-2, (short)-3) == -2 && System.Math.Max(ulong.MaxValue, 0UL) == ulong.MaxValue,
        System.Math.Min(1.5, -2.5) == -2.5 && System.Math.Max(1.5f, -2.5f) == 1.5f,
        double.IsNaN(System.Math.Min(double.NaN, 1.0)) && double.IsNaN(System.Math.Max(1.0, double.NaN)) && float.IsNaN(System.Math.Max(float.NaN, 0f)),
        1 / System.Math.Min(0.0, -0.0) < 0 && 1 / System.Math.Max(-0.0, 0.0) > 0,
        System.Math.Clamp(5, 0, 3) == 3 && System.Math.Clamp(-5, 0, 3) == 0 && System.Math.Clamp(2, 0, 3) == 2 && System.Math.Clamp(10UL, 20UL, 30UL) == 20UL,
        System.Math.Clamp((byte)250, (byte)0, (byte)100) == 100 && System.Math.Clamp(-1.5, -1.0, 1.0) == -1.0 && System.Math.Clamp((nint)7, 0, 4) == 4,
        Throws(() => System.Math.Clamp(1, 3, 2)),
        """, """
        static bool Throws(System.Action action)
        {
            try { action(); return false; }
            catch (System.ArgumentException) { return true; }
        }
        """);

    [Fact]
    public void NumbersFormat() => AssertChecks("""
        0.ToString() == "0" && 42.ToString() == "42" && (-42).ToString() == "-42",
        int.MinValue.ToString() == "-2147483648" && long.MinValue.ToString() == "-9223372036854775808",
        ulong.MaxValue.ToString() == "18446744073709551615" && ((byte)255).ToString() == "255",
        255.ToString("X") == "FF" && 255.ToString("x4") == "00ff" && (-1).ToString("X") == "FFFFFFFF" && ((sbyte)-1).ToString("X") == "FF",
        7.ToString("D3") == "007",
        1.5.ToString() == "1.5" && (-0.25).ToString() == "-0.25" && 100.0.ToString() == "100" && 0.0.ToString() == "0",
        1e20.ToString() == "1E+20" && 1.5e-7.ToString() == "1.5E-07" && 0.001.ToString() == "0.001",
        double.NaN.ToString() == "NaN" && (1 / 0.0).ToString() == "∞",
        0.1f.ToString() == "0.1" && 3.25f.ToString() == "3.25",
        true.ToString() == "True" && 'x'.ToString() == "x",
        """);

    [Fact]
    public void InterpolationAndFormat() => AssertChecks("""
        $"x = {42}, y = {"s"}, z = {1.5}" == "x = 42, y = s, z = 1.5",
        $"{255:X4}|{7,3}|{7,-3}|" == "00FF|  7|7  |",
        $"{(object)null}{new Thing()}" == "a thing",
        string.Format("{0} + {0} = {1}", 2, 4) == "2 + 2 = 4",
        string.Format("{{{0:x}}}", 255) == "{ff}",
        string.Format("[{0,4}]", "ab") == "[  ab]",
        """, """
        sealed class Thing { public override string ToString() => "a thing"; }
        """);

    [Fact]
    public void ObjectMembers() => AssertChecks("""
        new Plain().ToString() == "Program+Plain",
        new Generic<int>().ToString() == "Program+Generic`1[System.Int32]",
        new Plain().Equals(new Plain()) == false,
        Same(new Plain()),
        new Point { X = 1, Y = 2 }.Equals(new Point { X = 1, Y = 2 }) && !new Point { X = 1 }.Equals(new Point { X = 2 }),
        new Point { X = 1, Y = 2 }.GetHashCode() == new Point { X = 1, Y = 2 }.GetHashCode(),
        ((object)5).Equals(5) && !((object)5).Equals(6) && !((object)5).Equals(5L),
        new Point().ToString() == "Program+Point",
        new System.InvalidOperationException().Message == "Operation is not valid due to the current state of the object.",
        new Custom().Message == "Exception of type 'Program+Custom' was thrown.",
        new System.ArgumentNullException("name").Message == "Value cannot be null. (Parameter 'name')",
        new System.InvalidOperationException("outer", new Custom()).ToString().StartsWith("System.InvalidOperationException: outer ---> Program+Custom"),
        """, """
        sealed class Plain { }
        sealed class Generic<T> { }
        struct Point { public int X, Y; }
        sealed class Custom : System.Exception { }
        static bool Same(object o) => o.Equals(o) && o.GetHashCode() == o.GetHashCode() && object.ReferenceEquals(o, o);
        """);

    [Fact]
    public void Lists() => AssertChecks("""
        Build().Count == 5 && Build()[0] == 50 && Build()[4] == 10,
        Sorted() == "1,2,3,5,8,13",
        Removed() == "1,3,5",
        Build().Contains(30) && Build().IndexOf(20) == 3 && !Build().Contains(7),
        Sum(Build()) == 150,
        Strings(),
        ModifiedWhileEnumerating(),
        """, """
        static System.Collections.Generic.List<int> Build()
        {
            var list = new System.Collections.Generic.List<int>();
            for (int i = 1; i <= 5; i++)
                list.Insert(0, i * 10);
            return list;
        }
        static string Join(System.Collections.Generic.List<int> list)
        {
            var parts = new string[list.Count];
            for (int i = 0; i < list.Count; i++)
                parts[i] = list[i].ToString();
            return string.Join(",", parts);
        }
        static string Sorted()
        {
            var list = new System.Collections.Generic.List<int> { 8, 3, 13, 1, 5, 2 };
            list.Sort();
            return Join(list);
        }
        static string Removed()
        {
            var list = new System.Collections.Generic.List<int> { 1, 2, 3, 4, 5, 6 };
            list.RemoveAll(x => x % 2 == 0);
            return Join(list);
        }
        static int Sum(System.Collections.Generic.List<int> list)
        {
            int sum = 0;
            foreach (int x in list)
                sum += x;
            return sum;
        }
        static bool Strings()
        {
            var list = new System.Collections.Generic.List<string> { "pear", "apple", "fig" };
            list.Sort((a, b) => a.Length - b.Length);
            return list[0] == "fig" && list[2] == "apple" && list.IndexOf("pe" + "ar") == 1 && list.Remove("fig") && list.Count == 2;
        }
        static bool ModifiedWhileEnumerating()
        {
            var list = new System.Collections.Generic.List<int> { 1, 2 };
            try
            {
                foreach (int x in list)
                    list.Add(x);
            }
            catch (System.InvalidOperationException) { return true; }
            return false;
        }
        """);

    [Fact]
    public void Dictionaries() => AssertChecks("""
        Counts()["b"] == 2 && Counts()["a"] == 3 && Counts().Count == 3,
        !Counts().ContainsKey("z") && Counts().ContainsKey("c"),
        Missing(),
        Removing(),
        ManyIntegers(),
        Enumerating() == 6,
        DuplicateAdd(),
        StructKeys(),
        """, """
        static System.Collections.Generic.Dictionary<string, int> Counts()
        {
            var counts = new System.Collections.Generic.Dictionary<string, int>();
            foreach (string word in "a b a c b a".Split(' '))
            {
                counts.TryGetValue(word, out int count);
                counts[word] = count + 1;
            }
            return counts;
        }
        static bool Missing()
        {
            try { _ = Counts()["nope"]; }
            catch (System.Collections.Generic.KeyNotFoundException e) { return e.Message.Contains("nope"); }
            return false;
        }
        static bool Removing()
        {
            var d = Counts();
            return d.Remove("a") && !d.Remove("a") && d.Count == 2 && !d.ContainsKey("a") && d.TryAdd("a", 9) && d["a"] == 9;
        }
        static bool ManyIntegers()
        {
            var d = new System.Collections.Generic.Dictionary<int, int>();
            for (int i = 0; i < 1000; i++)
                d.Add(i, i * i);
            for (int i = 0; i < 1000; i += 2)
                d.Remove(i);
            for (int i = 0; i < 1000; i++)
            {
                bool found = d.TryGetValue(i, out int square);
                if (found != (i % 2 == 1) || (found && square != i * i))
                    return false;
            }
            return d.Count == 500;
        }
        static int Enumerating()
        {
            int sum = 0;
            foreach (var (word, count) in Counts())
                sum += count;
            return sum;
        }
        static bool DuplicateAdd()
        {
            var d = new System.Collections.Generic.Dictionary<string, int> { ["x"] = 1 };
            try { d.Add("x", 2); }
            catch (System.ArgumentException) { return d["x"] == 1; }
            return false;
        }
        struct Key : System.IEquatable<Key>
        {
            public int A, B;
            public bool Equals(Key other) => A == other.A && B == other.B;
            public override int GetHashCode() => A * 31 + B;
        }
        static bool StructKeys()
        {
            var d = new System.Collections.Generic.Dictionary<Key, string>();
            d[new Key { A = 1, B = 2 }] = "one-two";
            d[new Key { A = 2, B = 1 }] = "two-one";
            return d[new Key { A = 1, B = 2 }] == "one-two" && d.Count == 2;
        }
        """);

    [Fact]
    public void Spans() => AssertChecks("""
        SumOf(new int[] { 1, 2, 3, 4 }) == 10,
        SumOf(new System.Span<int>(new int[] { 1, 2, 3, 4 }, 1, 2)) == 5,
        Stackalloc() == 45,
        SliceAndCopy(),
        OutOfRange(),
        new string("hello".AsSpan().Slice(1, 3)) == "ell",
        """, """
        static int SumOf(System.ReadOnlySpan<int> values)
        {
            int sum = 0;
            foreach (int x in values)
                sum += x;
            return sum;
        }
        static int Stackalloc()
        {
            System.Span<int> numbers = stackalloc int[10];
            for (int i = 0; i < numbers.Length; i++)
                numbers[i] = i;
            return SumOf(numbers);
        }
        static bool SliceAndCopy()
        {
            var array = new int[] { 1, 2, 3, 4, 5 };
            System.Span<int> span = array;
            span.Slice(0, 3).CopyTo(span.Slice(2));  // overlapping: 1, 2, 1, 2, 3
            span.Slice(0, 1).Fill(9);
            return array[0] == 9 && array[1] == 2 && array[2] == 1 && array[3] == 2 && array[4] == 3;
        }
        static bool OutOfRange()
        {
            System.Span<int> span = new int[3];
            try { span[3] = 1; }
            catch (System.IndexOutOfRangeException) { return true; }
            return false;
        }
        """);
}

public partial class CodeGenTests
{
    [Fact]
    public void Nullables() => AssertChecks("""
        Maybe(true) == 5 && Maybe(false) == null && Maybe(true).HasValue && !Maybe(false).HasValue,
        Maybe(false).GetValueOrDefault(7) == 7 && (Maybe(true) ?? 9) == 5 && (Maybe(false) ?? 9) == 9,
        (object)Maybe(false) == null && (int)(object)Maybe(true) == 5,
        Unbox(null) == null && Unbox(5) == 5,
        BadUnbox(),
        (new object() as int?) == null && (((object)3) as int?) == 3,
        $"[{Maybe(true)}][{Maybe(false)}]" == "[5][]",
        Maybe(true) + 1 == 6 && Maybe(false) + 1 == null,
        """, """
        static int? Maybe(bool has) => has ? 5 : null;
        static int? Unbox(object o) => (int?)o;
        static bool BadUnbox()
        {
            try { Unbox("five"); }
            catch (System.InvalidCastException) { return true; }
            return false;
        }
        """);

    [Fact]
    public void Tuples() => AssertChecks("""
        MinMax(new[] { 3, 1, 4, 1, 5 }) == (1, 5),
        MinMax(new[] { 2 }).Max == 2,
        Swapped() == "2 1",
        (1, "a").ToString() == "(1, a)",
        (1, 2).GetHashCode() == (1, 2).GetHashCode() && !(1, 2).Equals((2, 1)),
        Deconstructed() == 7,
        """, """
        static (int Min, int Max) MinMax(int[] values)
        {
            int min = values[0], max = values[0];
            foreach (int v in values)
            {
                if (v < min) min = v;
                if (v > max) max = v;
            }
            return (min, max);
        }
        static string Swapped()
        {
            int a = 1, b = 2;
            (a, b) = (b, a);
            return a + " " + b;
        }
        static int Deconstructed()
        {
            var (x, y) = (3, 4);
            return x + y;
        }
        """);

    [Fact]
    public void Enums() => AssertChecks("""
        Color.Green.ToString() == "Green" && ((Color)7).ToString() == "7" && $"{Color.Blue}" == "Blue",
        (Access.Read | Access.Write).ToString() == "Read, Write" && Access.All.ToString() == "All" && Access.None.ToString() == "None",
        ((Access)16).ToString() == "16" && (Access.Read | (Access)16).ToString() == "17",
        Signed.Minus.ToString() == "Minus" && ((Signed)(-5)).ToString() == "-5",
        (Access.Read | Access.Write).HasFlag(Access.Write) && !Access.Read.HasFlag(Access.Write),
        Color.Green.Equals(Color.Green) && !Color.Green.Equals(Color.Blue) && Color.Green.GetHashCode() == Color.Green.GetHashCode(),
        """, """
        enum Color { Red, Green, Blue }
        [System.Flags] enum Access : byte { None = 0, Read = 1, Write = 2, Execute = 4, All = 7 }
        enum Signed : long { Minus = -1, Zero = 0 }
        """);
}
