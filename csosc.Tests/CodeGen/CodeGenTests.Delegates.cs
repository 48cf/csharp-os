namespace Csosc.Tests.CodeGen;

public partial class CodeGenTests
{
    [Fact]
    public void LambdaWithoutCaptures() => AssertReturns(7 * 6, """
        static int Run()
        {
            System.Func<int, int, int> multiply = (a, b) => a * b;
            return multiply(7, 6);
        }
        """);

    [Fact]
    public void ClosureCapturesAndChangesLocals() => AssertReturns(1 + 2 + 3 + 100, """
        static int Run()
        {
            int sum = 0;
            System.Action<int> add = x => sum += x;
            add(1);
            add(2);
            add(3);
            System.Func<int> read = () => sum + 100;
            return read();
        }
        """);

    [Fact]
    public void StaticMethodGroup() => AssertReturns(6 + 1, """
        static int Run()
        {
            System.Func<int, int> f = Increment;
            System.Func<int, int> again = Increment; // C# caches this one in a static field
            return f(5) + (f == again ? 1 : 0);
        }
        static int Increment(int x) => x + 1;
        """);

    [Fact]
    public void InstanceAndVirtualMethods() => AssertReturns(10 + 20 + 30, """
        class Base
        {
            public int Value;
            public int Get() => Value;
            public virtual int Twice() => Value * 2;
        }
        class Derived : Base
        {
            public override int Twice() => Value * 3;
        }
        static int Run()
        {
            Base a = new Base { Value = 10 };
            Base b = new Derived { Value = 10 };
            System.Func<int> get = a.Get;
            System.Func<int> twice = a.Twice;
            System.Func<int> thrice = b.Twice; // ldvirtftn: Derived's override
            return get() + twice() + thrice();
        }
        """);

    [Fact]
    public void InterfaceMethod() => AssertReturns(9, """
        interface IShape { int Area(); }
        sealed class Square(int side) : IShape { public int Area() => side * side; }
        static int Run()
        {
            IShape shape = new Square(3);
            System.Func<int> area = shape.Area;
            return area();
        }
        """);

    [Fact]
    public void ValueTypeMethodOnABoxedCopy() => AssertReturns(4 + 4, """
        struct Counter
        {
            public int Count;
            public int Next() => ++Count;
        }
        static int Run()
        {
            var counter = new Counter { Count = 3 };
            System.Func<int> next = counter.Next; // boxes a copy
            next();
            return next() - 1 + counter.Count + 1;
        }
        """);

    [Fact]
    public void ValueTypeInterfaceMethodOnABoxedCopy() => AssertReturns(10 + 7, """
        // Dispose implements an interface method, so it's virtual (and final): C# loads it with ldvirtftn.
        struct Resource : System.IDisposable
        {
            public Holder Holder;
            public int Code;
            public void Dispose() => Holder.Disposed += Code;
        }
        class Holder { public int Disposed; }
        static int Run()
        {
            var holder = new Holder();
            var resource = new Resource { Holder = holder, Code = 10 };
            System.Action dispose = resource.Dispose;
            dispose();
            resource.Code = 7;
            dispose = resource.Dispose;
            dispose();
            return holder.Disposed;
        }
        """);

    [Fact]
    public void ExtensionMethodClosedOverItsFirstArgument() => AssertReturns(3 * 3 + 2, """
        static int Run()
        {
            var box = new Box { Value = 3 };
            System.Func<int, int> f = box.Add;
            System.Func<int> squared = box.Squared;
            return squared() + f(2) - 3;
        }
        class Box { public int Value; }
        static int Squared(this Box box) => box.Value * box.Value;
        static int Add(this Box box, int x) => box.Value + x;
        """);

    [Fact]
    public void GenericMethodsTakeDelegates() => AssertReturns(1 + 4 + 9 + 16, """
        static int Run()
        {
            int[] values = [1, 2, 3, 4];
            int[] squares = Map(values, x => x * x);
            return Sum(squares, (total, x) => total + x);
        }
        static TResult[] Map<T, TResult>(T[] items, System.Func<T, TResult> f)
        {
            var result = new TResult[items.Length];
            for (int i = 0; i < items.Length; i++)
                result[i] = f(items[i]);
            return result;
        }
        static T Sum<T>(T[] items, System.Func<T, T, T> add)
        {
            T total = default;
            foreach (var item in items)
                total = add(total, item);
            return total;
        }
        """);

    [Fact]
    public void StructArgumentsAndReturns() => AssertReturns(3 + 4 - 2 + 10, """
        struct Point { public long X, Y, Z; }
        static int Run()
        {
            System.Func<Point, long, Point> offset = (p, by) => new Point { X = p.X + by, Y = p.Y + by, Z = p.Z };
            var moved = offset(new Point { X = 1, Y = 2, Z = 10 }, 2);
            System.Func<Point, long> sum = Sum;
            return (int)(moved.X + moved.Y - 2 + sum(new Point { Z = 10 }));
        }
        static long Sum(Point p) => p.X + p.Y + p.Z;
        """);

    [Fact]
    public void MulticastCallsEachInOrderAndReturnsTheLast() => AssertReturns(123 + 3, """
        static int s_log;
        static int Run()
        {
            System.Func<int> f = One;
            f += Two;
            f += Three;
            int last = f();
            return s_log + last;
        }
        static int One() { s_log = s_log * 10 + 1; return 1; }
        static int Two() { s_log = s_log * 10 + 2; return 2; }
        static int Three() { s_log = s_log * 10 + 3; return 3; }
        """);

    [Fact]
    public void MulticastRemove() => AssertReturns(13 + 100 + 10, """
        static int s_log;
        static int Run()
        {
            System.Action a = One;
            System.Action b = Two;
            System.Action c = Three;
            System.Action all = a + b + c;
            (all - b)();                        // 13
            int removedAll = (all - all) == null ? 100 : 0;
            System.Action left = all - (b + c); // just a
            int rest = left == a ? 10 : 0;
            return s_log + removedAll + rest;
        }
        static void One() => s_log = s_log * 10 + 1;
        static void Two() => s_log = s_log * 10 + 2;
        static void Three() => s_log = s_log * 10 + 3;
        """);

    [Fact]
    public void MulticastGivesEachItsOwnCopyOfStructArguments() => AssertReturns(2, """
        struct Value { public int X, Y, Z, W; }
        static int s_seen;
        static int Run()
        {
            System.Action<Value> f = Change;
            f += Change;
            f(new Value { X = 1 });
            return s_seen;
        }
        static void Change(Value v)
        {
            if (v.X == 1)
                s_seen++;
            v.X = 99;
        }
        """);

    [Fact]
    public void DelegateEquality() => AssertReturns(1 + 2 + 4, """
        sealed class Thing { public int Get() => 1; }
        static int Run()
        {
            var thing = new Thing();
            System.Func<int> a = thing.Get, b = thing.Get, c = new Thing().Get;
            return (a == b ? 1 : 0) + (a != c ? 2 : 0) + (a.Target == thing ? 4 : 0);
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos)]
    public void ExceptionsPropagateThroughInvoke(Unwinder unwinder) => AssertReturns(unwinder, 42, """
        static int Run()
        {
            System.Action fail = () => throw new System.InvalidOperationException();
            fail += () => { };
            try { fail(); }
            catch (System.InvalidOperationException) { return 42; }
            return 1;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos)]
    public void DelegateToAnInstanceMethodOfNullThrows(Unwinder unwinder) => AssertThrows(unwinder, "System.NullReferenceException", """
        sealed class Thing { public int Get() => 1; }
        static Thing s_none;
        static void Test() => Use(s_none.Get);
        static void Use(System.Func<int> f) { }
        """);
}
