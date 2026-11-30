namespace Csosc.Tests.CodeGen;

/// <summary>The garbage collector, with the 1 MiB heap each test program gets.</summary>
public partial class CodeGenTests
{
    private const string Node = """
        sealed class Node
        {
            public int Value;
            public Node Next;
            public Node(int value, Node next) { Value = value; Next = next; }
        }

        /// <summary>A list of count nodes, count down to 1.</summary>
        static Node List(int count)
        {
            Node list = null;
            for (int i = 1; i <= count; i++)
                list = new Node(i, list);
            return list;
        }

        static int Sum(Node list)
        {
            int sum = 0;
            for (; list != null; list = list.Next)
                sum += list.Value;
            return sum;
        }

        /// <summary>Allocates and drops many times more than the heap holds.</summary>
        static void MakeGarbage()
        {
            for (int i = 0; i < 20000; i++)
            {
                var garbage = new int[64 + i % 200];
                garbage[0] = i;
            }
        }
        """;

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos)]
    public void GarbageIsCollected(Unwinder unwinder) => AssertReturns(unwinder, 1, Node + """
        static int Run()
        {
            MakeGarbage();
            return Csos.Runtime.GC.CollectionCount > 0 ? 1 : 0;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos)]
    public void ObjectsReferencedFromTheStackSurvive(Unwinder unwinder) => AssertReturns(unwinder, 1, Node + """
        static int Run()
        {
            var list = List(1000);
            MakeGarbage();
            return Sum(list) == 500500 ? 1 : 0;
        }
        """);

    [Fact]
    public void ObjectsReferencedFromStaticsSurvive() => AssertReturns(1, Node + """
        static Node s_list;
        struct Pair { public long Tag; public Node First; public object Second; }
        static Pair s_pair;

        static int Run()
        {
            s_list = List(100);
            s_pair = new Pair { First = List(10), Second = List(20) };
            MakeGarbage();
            return Sum(s_list) == 5050 && Sum(s_pair.First) == 55 && Sum((Node)s_pair.Second) == 210 ? 1 : 0;
        }
        """);

    [Fact]
    public void ReferencesInArraysStructsAndBoxesAreFollowed() => AssertReturns(1, Node + """
        struct Holder { public int Id; public Node List; }

        static int Run()
        {
            var lists = new Node[10];
            var holders = new Holder[10];
            for (int i = 0; i < 10; i++)
            {
                lists[i] = List(10);
                holders[i] = new Holder { Id = i, List = List(20) };
            }
            object boxed = new Holder { Id = 99, List = List(30) };
            MakeGarbage();

            int sum = 0;
            for (int i = 0; i < 10; i++)
                sum += Sum(lists[i]) + Sum(holders[i].List);
            return sum == 10 * (55 + 210) && Sum(((Holder)boxed).List) == 465 ? 1 : 0;
        }
        """);

    [Fact]
    public void ClosuresKeepWhatTheyCaptureAlive() => AssertReturns(1, Node + """
        static int Run()
        {
            System.Func<int> sum = Summer(List(100));
            MakeGarbage();
            return sum() == 5050 ? 1 : 0;
        }

        static System.Func<int> Summer(Node list) => () => Sum(list);
        """);

    [Fact]
    public void AnInteriorReferenceKeepsItsObjectAlive() => AssertReturns(1, Node + """
        static int Run() => Check(ref NewArray()[500]);

        static int[] NewArray()
        {
            var array = new int[1000];
            for (int i = 0; i < array.Length; i++)
                array[i] = i;
            return array;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int Check(ref int element)
        {
            MakeGarbage();  // nothing else refers to the array
            return element == 500 ? 1 : 0;
        }
        """);

    [Fact]
    public void CollectingFreesMemory() => AssertReturns(1, """
        static int Run()
        {
            Csos.Runtime.GC.Collect();
            nuint before = Csos.Runtime.Heap.Used;
            nuint allocated = AllocateAndDrop();
            Csos.Runtime.GC.Collect();
            nuint after = Csos.Runtime.Heap.Used;
            // The stack is scanned conservatively: a stale copy of a reference may keep an object or two alive.
            return allocated >= 1000 * 112 && after - before < allocated / 2 ? 1 : 0;
        }

        /// <summary>Allocates objects nothing refers to afterwards; returns how much the heap grew.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static nuint AllocateAndDrop()
        {
            nuint before = Csos.Runtime.Heap.Used;
            for (int i = 0; i < 1000; i++)
                Csos.Runtime.GC.KeepAlive(new long[12]);
            return Csos.Runtime.Heap.Used - before;
        }

        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos)]
    public void LargeObjectsAreFreedAndReused(Unwinder unwinder) => AssertReturns(unwinder, 1, """
        static int Run()
        {
            long sum = 0;
            var keep = new long[40 * 1024];     // 320 KiB, alive throughout
            keep[keep.Length - 1] = 7;
            for (int i = 0; i < 100; i++)
            {
                var big = new long[20 * 1024];  // 160 KiB each: 16 MiB in all
                big[big.Length - 1] = i;
                sum += big[big.Length - 1];
            }
            return sum == 99 * 100 / 2 && keep[keep.Length - 1] == 7 ? 1 : 0;
        }
        """);

    [Theory, InlineData(Unwinder.Libgcc), InlineData(Unwinder.Csos)]
    public void ExceptionsThrownWhileCollecting(Unwinder unwinder) => AssertReturns(unwinder, 1, Node + """
        static int Run()
        {
            var list = List(500);
            int caught = 0;
            for (int i = 0; i < 5000; i++)
            {
                try { throw new System.InvalidOperationException(); }
                catch (System.InvalidOperationException) { caught++; }
                var garbage = new int[100];
            }
            return caught == 5000 && Sum(list) == 125250 ? 1 : 0;
        }
        """);

    [Fact]
    public void OverflowingTheMarkStackStillMarksEverything() => AssertReturns(1, Node + """
        static int Run()
        {
            // Wide rather than deep: an array of 5000 lists overflows the mark stack.
            var lists = new Node[5000];
            for (int i = 0; i < lists.Length; i++)
                lists[i] = new Node(i, new Node(1, null));
            lists[0] = List(1000);
            MakeGarbage();
            long sum = 0;
            for (int i = 1; i < lists.Length; i++)
                sum += Sum(lists[i]);
            return sum == (long)4999 * 5000 / 2 + 4999 && Sum(lists[0]) == 500500 ? 1 : 0;
        }
        """);

    [Fact]
    public void TypeInfosAndStaticRootsSayWhereReferencesAre()
    {
        string ir = CompileToIR("""
            class Mixed { public int A; public object B; public long C; public string D; }
            struct Pair { public int X; public object Y; }
            static object s_object;
            static Pair s_pair;
            static int s_number;

            static int Run()
            {
                s_object = new Mixed();
                s_object = new Pair[1];
                s_pair.Y = s_object;
                Csos.Runtime.GC.Collect();
                return s_number;
            }
            """);
        // Mixed: B and D, after the header and A, and after C. Pair[]: Y in each element.
        Assert.Matches(@"Mixed\.<GCInfo>"" = internal constant \{ i32, i32, \[2 x i32\] \} \{ i32 2, i32 0, \[2 x i32\] \[i32 16, i32 32\] \}", ir);
        Assert.Matches(@"Pair\[\]\.<GCInfo>"" = internal constant \{ i32, i32, \[1 x i32\] \} \{ i32 0, i32 1, \[1 x i32\] \[i32 8\] \}", ir);
        var roots = System.Text.RegularExpressions.Regex.Match(ir, @"@""<gc static roots table>"" = .*").Value;
        Assert.Contains("ptr @Program.s_object", roots);
        Assert.Contains("ptr getelementptr (i8, ptr @Program.s_pair, i64 8)", roots);
        Assert.DoesNotContain("s_number", roots);
    }
}
