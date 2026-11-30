using System.Collections.Immutable;
using System.Text;
using Csosc.LLVM;

namespace Csosc.Tests.LLVM;

public class ModuleWriterTests
{
    private static readonly IntegerType I32 = LLVMType.I32;

    [Fact]
    public void WritesAFunction()
    {
        var module = new Module();
        var add = module.AddFunction("add", new FunctionType(I32, [I32, I32]));
        add.Arguments[0].Name = "a";
        add.Arguments[1].Name = "b";
        var b = new IRBuilder();
        b.PositionAtEnd(add.AppendBlock("entry"));
        b.Ret(b.Binary(BinaryOp.Add, add.Arguments[0], add.Arguments[1], ArithmeticFlags.NoSignedWrap, "sum"));

        Assert.Equal("""

            define i32 @add(i32 %a, i32 %b) {
            entry:
              %sum = add nsw i32 %a, %b
              ret i32 %sum
            }

            """, ModuleWriter.Write(module).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void NumbersUnnamedValuesAndMakesNamesUnique()
    {
        var module = new Module();
        var f = module.AddFunction("f", new FunctionType(I32, [I32]));
        var b = new IRBuilder();
        b.PositionAtEnd(f.AppendBlock());
        var x = b.Binary(BinaryOp.Mul, f.Arguments[0], ConstantInt.Get(I32, 3), name: "x");
        var x1 = b.Binary(BinaryOp.Add, x, ConstantInt.Get(I32, -1), name: "x");
        var unnamed = b.Binary(BinaryOp.Sub, x1, x);
        b.Ret(unnamed);

        string ir = ModuleWriter.Write(module);
        Assert.Contains("define i32 @f(i32 %0) {\n1:\n", ir.ReplaceLineEndings("\n"));
        Assert.Contains("%x = mul i32 %0, 3", ir);
        Assert.Contains("%x.1 = add i32 %x, -1", ir);
        Assert.Contains("%2 = sub i32 %x.1, %x", ir);
        LLVMTools.Verify(ir);
    }

    [Fact]
    public void WritesAtomics()
    {
        var module = new Module();
        var f = module.AddFunction("f", new FunctionType(I32, [LLVMType.Ptr, LLVMType.Ptr]));
        f.Arguments[0].Name = "p";
        f.Arguments[1].Name = "q";
        var b = new IRBuilder();
        b.PositionAtEnd(f.AppendBlock("entry"));
        var loaded = b.Load(I32, f.Arguments[0], isVolatile: true, ordering: AtomicOrdering.Acquire, name: "loaded");
        b.Store(loaded, f.Arguments[0], isVolatile: true, ordering: AtomicOrdering.Release);
        var old = b.AtomicRMW(AtomicRMWOp.Add, f.Arguments[0], ConstantInt.Get(I32, 1), AtomicOrdering.SequentiallyConsistent, "old");
        var pair = b.CmpXchg(f.Arguments[1], f.Arguments[0], f.Arguments[1], AtomicOrdering.AcquireRelease, AtomicOrdering.Acquire, "pair");
        b.AtomicRMW(AtomicRMWOp.Xchg, f.Arguments[1], b.ExtractValue(pair, 0, "seen"), AtomicOrdering.Monotonic, "swapped");
        b.Fence(AtomicOrdering.SequentiallyConsistent);
        b.Ret(old);

        string ir = ModuleWriter.Write(module);
        Assert.Contains("%loaded = load atomic volatile i32, ptr %p acquire, align 4", ir);
        Assert.Contains("store atomic volatile i32 %loaded, ptr %p release, align 4", ir);
        Assert.Contains("%old = atomicrmw add ptr %p, i32 1 seq_cst, align 4", ir);
        Assert.Contains("%pair = cmpxchg ptr %q, ptr %p, ptr %q acq_rel acquire, align 8", ir);
        Assert.Contains("%swapped = atomicrmw xchg ptr %q, ptr %seen monotonic, align 8", ir);
        Assert.Contains("fence seq_cst", ir);
        LLVMTools.Verify(ir);
    }

    [Theory]
    [InlineData("Csos.Kernel.Program.Main", "@Csos.Kernel.Program.Main")]
    [InlineData("_start", "@_start")]
    [InlineData("has space", "@\"has space\"")]
    [InlineData("1st", "@\"1st\"")]
    [InlineData("quote\"back\\slash", "@\"quote\\22back\\5Cslash\"")]
    [InlineData("π", "@\"\\CF\\80\"")]
    public void QuotesNamesOnlyWhenNeeded(string name, string expected) =>
        Assert.Equal(expected, LLVMNames.Format('@', name));

    [Fact]
    public void WrapsIntegerConstantsToTheirWidth()
    {
        Assert.Equal(-1, (int)ConstantInt.Get(LLVMType.I8, 255).Value);
        Assert.Equal(1, (int)ConstantInt.Get(LLVMType.I8, 257).Value);
        Assert.Equal(-128, (int)ConstantInt.Get(LLVMType.I8, -128).Value);
        Assert.Equal(-1, (int)ConstantInt.Bool(true).Value);
    }

    [Fact]
    public void RejectsMistypedInstructions()
    {
        var i64 = ConstantInt.Get(LLVMType.I64, 1);
        var i32 = ConstantInt.Get(I32, 1);
        Assert.Throws<ArgumentException>(() => new BinaryInstruction(BinaryOp.Add, i32, i64));
        Assert.Throws<ArgumentException>(() => new BinaryInstruction(BinaryOp.FAdd, i32, i32));
        Assert.Throws<ArgumentException>(() => new BinaryInstruction(BinaryOp.Or, i32, i32, ArithmeticFlags.NoSignedWrap));
        Assert.Throws<ArgumentException>(() => new CastInstruction(CastOp.ZExt, i64, I32));
        Assert.Throws<ArgumentException>(() => new CondBranchInstruction(i32, null!, null!));
        Assert.Throws<ArgumentException>(() => new CallInstruction(new FunctionType(LLVMType.Void, [I32]), new ConstantNull(LLVMType.Ptr), [i64]));
    }

    [Fact]
    public void RejectsInstructionsAfterTheTerminator()
    {
        var f = new Module().AddFunction("f", new FunctionType(LLVMType.Void, []));
        var b = new IRBuilder();
        b.PositionAtEnd(f.AppendBlock());
        b.RetVoid();
        Assert.Throws<InvalidOperationException>(() => b.RetVoid());
    }

    [Fact]
    public void RejectsBlocksWithoutATerminator()
    {
        var module = new Module();
        module.AddFunction("f", new FunctionType(LLVMType.Void, [])).AppendBlock();
        Assert.Throws<InvalidOperationException>(() => ModuleWriter.Write(module));
    }

    /// <summary>Uses every kind of type, constant, global and instruction, and has LLVM check the result.</summary>
    [Fact]
    public void WritesIRThatLLVMAccepts()
    {
        var module = new Module { SourceFileName = "everything.cs" };
        var i8 = LLVMType.I8;
        var i64 = LLVMType.I64;
        var ptr = LLVMType.Ptr;

        var node = module.AddNamedStruct("Node");
        node.SetBody([I32, ptr]); // refers to itself through the ptr
        module.AddNamedStruct("Opaque");
        var packed = new StructType([i8, I32], packed: true);

        var greeting = module.AddGlobalVariable(".str.hello", new ArrayType(i8, 7));
        greeting.Initializer = new ConstantBytes([.. Encoding.UTF8.GetBytes("hello\n"), 0]);
        greeting.Linkage = Linkage.Private;
        greeting.IsConstant = true;

        var head = module.AddGlobalVariable("head", node);
        head.Initializer = new ConstantStruct(node, [ConstantInt.Get(I32, 7), new ConstantNull(ptr)]);
        head.Alignment = 8;

        var table = module.AddGlobalVariable("table", new ArrayType(packed, 2));
        table.Initializer = new ConstantArray(packed, [
            new ConstantStruct(packed, [ConstantInt.Get(i8, 1), ConstantInt.Get(I32, 2)]),
            new ConstantZero(packed),
        ]);
        table.Section = ".data.table";
        table.Linkage = Linkage.Internal;

        var external = module.AddGlobalVariable("defined_elsewhere", i64);
        external.IsThreadLocal = true;
        var weak = module.AddGlobalVariable("maybe_defined", I32);
        weak.Linkage = Linkage.ExternWeak;

        var puts = module.AddFunction("puts", new FunctionType(I32, [ptr]));
        var printf = module.AddFunction("printf", new FunctionType(I32, [ptr], isVarArg: true));
        puts.Arguments[0].Attributes.Add("nocapture");

        var helper = module.AddFunction("helper", new FunctionType(LLVMType.Double, [LLVMType.Float]));
        helper.Linkage = Linkage.Internal;
        helper.CallingConvention = CallingConvention.Fast;
        helper.Attributes.Add("nounwind");
        var b = new IRBuilder();
        b.PositionAtEnd(helper.AppendBlock());
        var widened = b.Cast(CastOp.FPExt, helper.Arguments[0], LLVMType.Double);
        var isNaN = b.FCmp(FloatPredicate.Uno, widened, widened);
        b.Ret(b.Select(isNaN, new ConstantFloat(LLVMType.Double, 0.1), b.Binary(BinaryOp.FMul, widened, new ConstantFloat(LLVMType.Double, 2.5))));

        var main = module.AddFunction("Csos.Kernel.Program.Main", new FunctionType(I32, [I32, ptr]));
        main.Section = ".text.main";
        var argc = main.Arguments[0];
        var entry = main.AppendBlock("entry");
        var loop = main.AppendBlock("loop");
        var done = main.AppendBlock("done");
        var one = main.AppendBlock();
        var other = main.AppendBlock();

        b.PositionAtEnd(entry);
        var slot = b.Alloca(I32, 4, "slot");
        b.Store(argc, slot, 4, isVolatile: true);
        var loaded = b.Load(I32, slot, 4, isVolatile: true);
        var field = b.GetElementPtr(node, head, [ConstantInt.Get(I32, 0), ConstantInt.Get(I32, 1)], inBounds: true, "next");
        var address = b.Cast(CastOp.PtrToInt, field, i64);
        var back = b.Cast(CastOp.IntToPtr, address, ptr);
        b.Store(new ConstantNull(ptr), back);
        b.Call(puts, [greeting]);
        b.Call(printf, [greeting, loaded, ConstantInt.Get(i64, 5)]);
        b.Call(helper, [new ConstantFloat(LLVMType.Float, 1.5)]);
        b.Call(new FunctionType(LLVMType.Void, []), new InlineAsm(new FunctionType(LLVMType.Void, []), "nop", "~{memory}", hasSideEffects: true), []);
        b.Br(loop);

        b.PositionAtEnd(loop);
        var i = b.Phi(I32, "i");
        var next = b.Binary(BinaryOp.Add, i, ConstantInt.Get(I32, 1), ArithmeticFlags.NoUnsignedWrap | ArithmeticFlags.NoSignedWrap);
        i.AddIncoming(ConstantInt.Get(I32, 0), entry);
        i.AddIncoming(next, loop);
        b.CondBr(b.ICmp(IntPredicate.Slt, next, loaded), loop, done);

        b.PositionAtEnd(done);
        var sw = b.Switch(b.Binary(BinaryOp.URem, next, ConstantInt.Get(I32, 3)), other);
        sw.AddCase(ConstantInt.Get(I32, 1), one);
        sw.AddCase(ConstantInt.Get(I32, 2), one);

        b.PositionAtEnd(one);
        b.Ret(b.Cast(CastOp.Trunc, b.Cast(CastOp.SExt, next, i64), I32));

        b.PositionAtEnd(other);
        b.Unreachable();

        LLVMTools.Verify(ModuleWriter.Write(module));
    }

    [Fact]
    public void WritesExceptionHandling()
    {
        var module = new Module();
        var ptr = LLVMType.Ptr;
        var landingPadType = new StructType([ptr, I32]);
        var personality = module.AddFunction("personality", new FunctionType(I32, [], isVarArg: true));
        var mayThrow = module.AddFunction("may_throw", new FunctionType(I32, [I32]));
        var typeInfo = module.AddGlobalVariable("type_info", LLVMType.I8);
        var f = module.AddFunction("f", new FunctionType(I32, []));
        f.Personality = personality;
        var entry = f.AppendBlock("entry");
        var ok = f.AppendBlock("ok");
        var pad = f.AppendBlock("pad");
        var b = new IRBuilder();

        b.PositionAtEnd(entry);
        var result = b.Invoke(mayThrow.FunctionType, mayThrow, [ConstantInt.Get(I32, 1)], ok, pad, name: "result");
        b.PositionAtEnd(ok);
        b.Ret(result);
        b.PositionAtEnd(pad);
        var landingPad = b.LandingPad(landingPadType, isCleanup: true, "lp");
        landingPad.AddCatch(typeInfo);
        landingPad.AddCatch(new ConstantNull(ptr));
        var exception = b.ExtractValue(landingPad, 0, "exception");
        b.Resume(b.InsertValue(new Poison(landingPadType), exception, 0, "again"));

        string ir = ModuleWriter.Write(module).ReplaceLineEndings("\n");
        Assert.Contains("define i32 @f() personality ptr @personality {", ir);
        Assert.Contains("""
              %result = invoke i32 @may_throw(i32 1)
                      to label %ok unwind label %pad
            """, ir);
        Assert.Contains("""
              %lp = landingpad { ptr, i32 } cleanup
                      catch ptr @type_info
                      catch ptr null
              %exception = extractvalue { ptr, i32 } %lp, 0
              %again = insertvalue { ptr, i32 } poison, ptr %exception, 0
              resume { ptr, i32 } %again
            """, ir);
        LLVMTools.Verify(ir);
        Assert.Throws<ArgumentException>(() => new ExtractValueInstruction(landingPad, 2));
        Assert.Throws<ArgumentException>(() => new InsertValueInstruction(landingPad, ConstantInt.Get(I32, 0), 0));
    }

    /// <summary>Builds an iterative factorial, then has lli run it.</summary>
    [Fact]
    public void WritesIRThatRuns()
    {
        var module = new Module();
        var factorial = module.AddFunction("factorial", new FunctionType(I32, [I32]));
        var n = factorial.Arguments[0];
        n.Name = "n";
        var entry = factorial.AppendBlock("entry");
        var loop = factorial.AppendBlock("loop");
        var exit = factorial.AppendBlock("exit");
        var b = new IRBuilder();

        b.PositionAtEnd(entry);
        b.Br(loop);

        b.PositionAtEnd(loop);
        var i = b.Phi(I32, "i");
        var product = b.Phi(I32, "product");
        var nextProduct = b.Binary(BinaryOp.Mul, product, i);
        var nextI = b.Binary(BinaryOp.Add, i, ConstantInt.Get(I32, 1));
        i.AddIncoming(ConstantInt.Get(I32, 1), entry);
        i.AddIncoming(nextI, loop);
        product.AddIncoming(ConstantInt.Get(I32, 1), entry);
        product.AddIncoming(nextProduct, loop);
        b.CondBr(b.ICmp(IntPredicate.Sgt, nextI, n), exit, loop);

        b.PositionAtEnd(exit);
        b.Ret(nextProduct);

        var main = module.AddFunction("main", new FunctionType(I32, []));
        b.PositionAtEnd(main.AppendBlock());
        b.Ret(b.Call(factorial, [ConstantInt.Get(I32, 5)]));

        Assert.Equal(120, LLVMTools.Interpret(ModuleWriter.Write(module)));
    }
}
