using System.Reflection;
using System.Reflection.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sherlock.MCP.Runtime;
using Sherlock.MCP.Runtime.ApiDiff;
using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Tests;

public class ApiDiffEdgeCasesTests
{
    private static readonly IInspectionContextProvider Contexts = new SharedInspectionContextProvider(new RuntimeOptions());

    private static ApiDiffResult Compare(string leftSource, string rightSource, params MetadataReference[] extraReferences)
    {
        var leftPath = Emit("Test.Lib", leftSource, extraReferences);
        var rightPath = Emit("Test.Lib", rightSource, extraReferences);
        return new ApiDiffService(Contexts).Compare(leftPath, null, rightPath, null);
    }

    private static string Emit(string assemblyName, string source, params MetadataReference[] extraReferences)
    {
        var directory = TestHandles.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var assemblyPath = Path.Combine(directory, $"{assemblyName}.dll");
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var references = PdbFixtures.PlatformReferences().Concat(extraReferences);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, deterministic: true));

        using var peStream = File.Create(assemblyPath);
        var result = compilation.Emit(peStream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return assemblyPath;
    }

    private static string EmitCyclicClosedAssembly(bool includeProtectedMembers)
    {
        var directory = TestHandles.NewStateDirectory();
        Directory.CreateDirectory(directory);
        var assemblyPath = Path.Combine(directory, "CyclicClosed.dll");

        var ab = new PersistedAssemblyBuilder(new AssemblyName("CyclicClosed"), typeof(object).Assembly);
        var mb = ab.DefineDynamicModule("CyclicClosed.dll");

        var attrType = mb.DefineType(
            "System.Runtime.CompilerServices.IsClosedTypeAttribute",
            TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.Class,
            typeof(Attribute));
        var attrCtor = attrType.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        attrCtor.GetILGenerator().Emit(OpCodes.Ret);
        var derivedField = attrType.DefineField("_derivedTypes", typeof(Type[]), FieldAttributes.Private);
        var derivedProp = attrType.DefineProperty("DerivedTypes", PropertyAttributes.None, typeof(Type[]), null);
        var getter = attrType.DefineMethod("get_DerivedTypes", MethodAttributes.Public, typeof(Type[]), Type.EmptyTypes);
        var getterIl = getter.GetILGenerator();
        getterIl.Emit(OpCodes.Ldarg_0);
        getterIl.Emit(OpCodes.Ldfld, derivedField);
        getterIl.Emit(OpCodes.Ret);
        var setter = attrType.DefineMethod("set_DerivedTypes", MethodAttributes.Public, typeof(void), [typeof(Type[])]);
        var setterIl = setter.GetILGenerator();
        setterIl.Emit(OpCodes.Ldarg_0);
        setterIl.Emit(OpCodes.Ldarg_1);
        setterIl.Emit(OpCodes.Stfld, derivedField);
        setterIl.Emit(OpCodes.Ret);
        derivedProp.SetGetMethod(getter);
        derivedProp.SetSetMethod(setter);
        attrType.CreateType();

        var cycleA = mb.DefineType("Demo.CycleA", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Class);
        var cycleB = mb.DefineType("Demo.CycleB", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Class);
        var selfCycle = mb.DefineType("Demo.SelfCycle", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Class);

        if (includeProtectedMembers)
        {
            DefineProtectedMethod(cycleA, "SecretA");
            DefineProtectedMethod(cycleB, "SecretB");
            DefineProtectedMethod(selfCycle, "SecretSelf");
        }

        cycleA.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, [], [derivedProp], [new Type[] { cycleB }]));
        cycleB.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, [], [derivedProp], [new Type[] { cycleA }]));
        selfCycle.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, [], [derivedProp], [new Type[] { selfCycle }]));

        cycleA.CreateType();
        cycleB.CreateType();
        selfCycle.CreateType();

        ab.Save(assemblyPath);
        return assemblyPath;

        static void DefineProtectedMethod(TypeBuilder tb, string name)
        {
            var m = tb.DefineMethod(name, MethodAttributes.Family, typeof(void), Type.EmptyTypes);
            m.GetILGenerator().Emit(OpCodes.Ret);
        }
    }

    private static ApiChange TypeChange(ApiDiffResult diff, string type) =>
        Assert.Single(diff.Changes, c => c.Scope == ApiChangeScope.Type && c.TypeName == type);

    private static ApiChange MemberChange(ApiDiffResult diff, string type, string member, ApiChangeKind? kind = null) =>
        Assert.Single(diff.Changes, c => c.Scope == ApiChangeScope.Member && c.TypeName == type && c.MemberName == member && (kind == null || c.Change == kind));

    private static void AssertReason(ApiChange change, string fragment, bool breaking) =>
        Assert.Contains(change.Reasons, r => r.Description.Contains(fragment, StringComparison.Ordinal) && r.Breaking == breaking);

    [Fact]
    public void AbstractMethodMadeNonVirtual_IsBreaking()
    {
        var diff = Compare(
            """
            namespace Demo
            {
                public abstract class Base
                {
                    public abstract void ToNonVirtual();
                    public abstract void ToVirtual();
                }
            }
            """,
            """
            namespace Demo
            {
                public class Base
                {
                    public void ToNonVirtual() { }
                    public virtual void ToVirtual() { }
                }
            }
            """);

        var nonVirtual = MemberChange(diff, "Demo.Base", "ToNonVirtual");
        Assert.True(nonVirtual.Breaking);
        AssertReason(nonVirtual, "no longer abstract", breaking: false);
        AssertReason(nonVirtual, "no longer virtual", breaking: true);

        var madeVirtual = MemberChange(diff, "Demo.Base", "ToVirtual");
        Assert.False(madeVirtual.Breaking);
        AssertReason(madeVirtual, "no longer abstract", breaking: false);
    }

    [Fact]
    public void ExtensibilityGating_ForSealedAbstractAndVirtual()
    {
        var diff = Compare(
            """
            namespace Demo
            {
                public class InternalCtorToSeal { internal InternalCtorToSeal() { } }
                public class ProtectedCtorToAbstract { protected ProtectedCtorToAbstract() { } }
                public class PublicCtorToAbstract { public PublicCtorToAbstract() { } }
                public class InternalCtorVirtual
                {
                    internal InternalCtorVirtual() { }
                    public virtual void Hook() { }
                }
                public abstract class InternalCtorToAbstractMethod
                {
                    internal InternalCtorToAbstractMethod() { }
                    public virtual void Work() { }
                }
            }
            """,
            """
            namespace Demo
            {
                public sealed class InternalCtorToSeal { internal InternalCtorToSeal() { } }
                public abstract class ProtectedCtorToAbstract { protected ProtectedCtorToAbstract() { } }
                public abstract class PublicCtorToAbstract { public PublicCtorToAbstract() { } }
                public class InternalCtorVirtual
                {
                    internal InternalCtorVirtual() { }
                    public void Hook() { }
                }
                public abstract class InternalCtorToAbstractMethod
                {
                    internal InternalCtorToAbstractMethod() { }
                    public abstract void Work();
                }
            }
            """);

        Assert.False(TypeChange(diff, "Demo.InternalCtorToSeal").Breaking);
        Assert.False(TypeChange(diff, "Demo.ProtectedCtorToAbstract").Breaking);
        Assert.True(TypeChange(diff, "Demo.PublicCtorToAbstract").Breaking);
        Assert.False(MemberChange(diff, "Demo.InternalCtorVirtual", "Hook").Breaking);
        Assert.False(MemberChange(diff, "Demo.InternalCtorToAbstractMethod", "Work").Breaking);
    }

    [Fact]
    public void CyclicClosedHierarchy_DoesNotStackOverflow()
    {
        var left = EmitCyclicClosedAssembly(includeProtectedMembers: true);
        var right = EmitCyclicClosedAssembly(includeProtectedMembers: false);

        var diff = new ApiDiffService(Contexts).Compare(left, null, right, null);

        Assert.Empty(diff.Changes);
    }

    [Fact]
    public void ClosedHierarchyWithInternalDerivedType_DoesNotLeakProtectedMembers()
    {
        const string polyfill = """
            namespace System.Runtime.CompilerServices
            {
                [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false)]
                internal sealed class IsClosedTypeAttribute : System.Attribute
                {
                    public System.Type[] DerivedTypes { get; set; } = [];
                }
            }
            """;

        var diff = Compare(
            polyfill + """
            namespace Demo
            {
                public closed class ClosedWithInternal
                {
                    protected void HiddenMethod() { }
                    protected class HiddenNested { }
                }
                internal class InternalChild : ClosedWithInternal { public InternalChild() { } }
            }
            """,
            polyfill + """
            namespace Demo
            {
                public closed class ClosedWithInternal { }
                internal class InternalChild : ClosedWithInternal { public InternalChild() { } }
            }
            """);

        Assert.Empty(diff.Changes);
    }

    [Fact]
    public void Overrides_CaptureSealedReAbstractedCovariantAndHiding()
    {
        var diff = Compare(
            """
            namespace Demo
            {
                public class Animal { }
                public class Dog : Animal { }

                public class Base
                {
                    public virtual void ToSeal() { }
                    public virtual void AddedSealed() { }
                    public virtual void ToReAbstract() { }
                    public virtual Animal Clone() => new Animal();
                    public virtual Animal DropCovariant() => new Animal();
                    public virtual void OverrideToNew() { }
                    public virtual void OverrideToNewVirtual() { }
                }

                public abstract class Derived : Base
                {
                    public override void ToSeal() { }
                    public override void ToReAbstract() { }
                    public override Dog Clone() => new Dog();
                    public override Dog DropCovariant() => new Dog();
                    public override void OverrideToNew() { }
                    public override void OverrideToNewVirtual() { }
                    public override string ToString() => "v1";
                }

                public sealed class SealedDerived : Base
                {
                    public override void ToSeal() { }
                }
            }
            """,
            """
            namespace Demo
            {
                public class Animal { }
                public class Dog : Animal { }

                public class Base
                {
                    public virtual void ToSeal() { }
                    public virtual void AddedSealed() { }
                    public virtual void ToReAbstract() { }
                    public virtual Animal Clone() => new Animal();
                    public virtual Animal DropCovariant() => new Animal();
                    public virtual void OverrideToNew() { }
                    public virtual void OverrideToNewVirtual() { }
                }

                public abstract class Derived : Base
                {
                    public sealed override void ToSeal() { }
                    public sealed override void AddedSealed() { }
                    public abstract override void ToReAbstract();
                    public override Animal Clone() => new Animal();
                    public new void OverrideToNew() { }
                    public new virtual void OverrideToNewVirtual() { }
                    public override int GetHashCode() => 42;
                }

                public sealed class SealedDerived : Base
                {
                    public sealed override void ToSeal() { }
                }
            }
            """);

        AssertReason(MemberChange(diff, "Demo.Derived", "ToSeal"), "override became sealed", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Derived", "AddedSealed", ApiChangeKind.Added), "sealed override added", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Derived", "ToReAbstract"), "became abstract", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Derived", "Clone"), "return type changed from Dog to Animal", breaking: true);
        Assert.True(MemberChange(diff, "Demo.Derived", "DropCovariant", ApiChangeKind.Removed).Breaking);
        AssertReason(MemberChange(diff, "Demo.Derived", "OverrideToNew"), "no longer overrides base member", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Derived", "OverrideToNewVirtual"), "no longer overrides base member", breaking: true);
        Assert.False(MemberChange(diff, "Demo.SealedDerived", "ToSeal").Breaking);
        Assert.DoesNotContain(diff.Changes, c => c.MemberName is "ToString" or "GetHashCode");
    }

    [Fact]
    public void GenericVarianceAndConstraints_CoversVarianceAllowsRefStructUnmanagedAndStructRelaxation()
    {
        var diff = Compare(
            """
            namespace Demo
            {
                public interface ILostOut<out T> { }
                public interface IFlipped<out T> { }
                public interface IAddedOut<T> { }

                public class LostAllows<T> where T : allows ref struct { }
                public class AddedAllows<T> { }
                public class StructToUnmanaged<T> where T : struct { }
                public class StructToNew<T> where T : struct { }
                public class UnmanagedToStruct<T> where T : unmanaged { }
                public class UnmanagedToNew<T> where T : unmanaged { }
            }
            """,
            """
            namespace Demo
            {
                public interface ILostOut<T> { }
                public interface IFlipped<in T> { }
                public interface IAddedOut<out T> { }

                public class LostAllows<T> { }
                public class AddedAllows<T> where T : allows ref struct { }
                public class StructToUnmanaged<T> where T : unmanaged { }
                public class StructToNew<T> where T : new() { }
                public class UnmanagedToStruct<T> where T : struct { }
                public class UnmanagedToNew<T> where T : new() { }
            }
            """);

        AssertReason(TypeChange(diff, "Demo.ILostOut<T>"), "no longer covariant (out)", breaking: true);
        AssertReason(TypeChange(diff, "Demo.IFlipped<T>"), "variance changed from 'out' to 'in'", breaking: true);
        Assert.False(TypeChange(diff, "Demo.IAddedOut<T>").Breaking);

        AssertReason(TypeChange(diff, "Demo.LostAllows<T>"), "allows ref struct", breaking: true);
        Assert.False(TypeChange(diff, "Demo.AddedAllows<T>").Breaking);
        AssertReason(TypeChange(diff, "Demo.StructToUnmanaged<T>"), "T : unmanaged", breaking: true);

        var structToNew = TypeChange(diff, "Demo.StructToNew<T>");
        Assert.False(structToNew.Breaking);
        Assert.DoesNotContain(structToNew.Reasons, r => r.Description.Contains("new()", StringComparison.Ordinal));

        Assert.False(TypeChange(diff, "Demo.UnmanagedToStruct<T>").Breaking);
        Assert.False(TypeChange(diff, "Demo.UnmanagedToNew<T>").Breaking);
    }

    [Fact]
    public void EnumStructRequiredParamsRefReadonlyDecimalAndCheckedOperators_AreTracked()
    {
        var diff = Compare(
            """
            using System;
            using System.Diagnostics.CodeAnalysis;

            namespace Demo
            {
                public enum Status : int { Ok = 1 }
                public struct ToRefStruct { public int X; }
                public ref struct FromRefStruct { public int X; }
                public readonly struct LostReadOnly { public int X { get; } }
                public struct BecameReadOnly { public int X { get; } }

                public class Model
                {
                    public string BecameRequired { get; set; } = "";
                    public required string LostRequired { get; set; }
                    [SetsRequiredMembers]
                    public Model(string value) => LostRequired = value;
                }

                public class Ops
                {
                    public const decimal Rate = 1.5m;
                    public const decimal Price = 10.0m;

                    public void ParamsRemoved(params ReadOnlySpan<int> xs) { }
                    public void ParamsAdded(ReadOnlySpan<int> xs) { }
                    public void RefReadonly(in int a, ref readonly int b) { }
                }

                public readonly struct Num
                {
                    public static explicit operator int(Num n) => 0;
                    public static explicit operator checked int(Num n) => 0;
                    public static explicit operator long(Num n) => 0L;
                    public static explicit operator checked long(Num n) => 0L;
                }
            }
            """,
            """
            using System;
            using System.Diagnostics.CodeAnalysis;

            namespace Demo
            {
                public enum Status : byte { Ok = 1 }
                public ref struct ToRefStruct { public int X; }
                public struct FromRefStruct { public int X; }
                public struct LostReadOnly { public int X { get; } }
                public readonly struct BecameReadOnly { public int X { get; } }

                public class Model
                {
                    public required string BecameRequired { get; set; }
                    public string LostRequired { get; set; } = "";
                    public required int AddedRequired { get; set; }
                    public Model(string value) => LostRequired = value;
                }

                public class Ops
                {
                    public static readonly decimal Rate = 1.5m;
                    public const decimal Price = 20.5m;

                    public void ParamsRemoved(ReadOnlySpan<int> xs) { }
                    public void ParamsAdded(params ReadOnlySpan<int> xs) { }
                    public void RefReadonly(ref readonly int a, ref int b) { }
                }

                public readonly struct Num
                {
                    public static explicit operator int(Num n) => 0;
                    public static explicit operator checked int(Num n) => 0;
                    public static explicit operator long(Num n) => 0L;
                }
            }
            """);

        AssertReason(TypeChange(diff, "Demo.Status"), "enum underlying type changed from int to byte", breaking: true);
        AssertReason(TypeChange(diff, "Demo.ToRefStruct"), "became a ref struct", breaking: true);
        Assert.False(TypeChange(diff, "Demo.FromRefStruct").Breaking);
        AssertReason(TypeChange(diff, "Demo.LostReadOnly"), "no longer readonly", breaking: true);
        Assert.False(TypeChange(diff, "Demo.BecameReadOnly").Breaking);

        AssertReason(MemberChange(diff, "Demo.Model", "BecameRequired"), "became required", breaking: true);
        Assert.False(MemberChange(diff, "Demo.Model", "LostRequired").Breaking);
        AssertReason(MemberChange(diff, "Demo.Model", "AddedRequired", ApiChangeKind.Added), "required member added", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Model", ".ctor"), "no longer sets required members", breaking: true);

        AssertReason(MemberChange(diff, "Demo.Ops", "Rate"), "no longer const", breaking: true);
        var price = MemberChange(diff, "Demo.Ops", "Price");
        Assert.False(price.Breaking);
        AssertReason(price, "constant value changed from 10.0 to 20.5", breaking: false);

        AssertReason(MemberChange(diff, "Demo.Ops", "ParamsRemoved"), "no longer params", breaking: true);
        Assert.False(MemberChange(diff, "Demo.Ops", "ParamsAdded").Breaking);

        var refReadonly = MemberChange(diff, "Demo.Ops", "RefReadonly");
        Assert.True(refReadonly.Breaking);
        AssertReason(refReadonly, "'in' to 'ref readonly'", breaking: true);
        AssertReason(refReadonly, "'ref readonly' to 'ref'", breaking: true);

        var removedOp = MemberChange(diff, "Demo.Num", "op_CheckedExplicit", ApiChangeKind.Removed);
        Assert.True(removedOp.Breaking);
        Assert.Contains("long op_CheckedExplicit", removedOp.LeftSignature, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtensionMembers_DistinguishStaticVsInstanceReceiverMovesStrippingAndModifiers()
    {
        var diff = Compare(
            """
            using System;

            namespace Demo
            {
                public static class Ext
                {
                    extension(string s)
                    {
                        public bool Flip => s.Length == 0;
                        public int StripBlock() => s.Length;
                    }

                    extension(string)
                    {
                        public static int Moved(string raw) => raw.Length;
                        public static int StripStatic(string raw) => raw.Length;
                    }

                    public static int StripThis(this string s) => s.Length;

                    extension(in DateTime when)
                    {
                        public int Decade => when.Year / 10;
                    }
                }
            }
            """,
            """
            using System;

            namespace Demo
            {
                public static class Ext
                {
                    extension(string)
                    {
                        public static bool Flip => true;
                    }

                    extension(int)
                    {
                        public static int Moved(string raw) => raw.Length;
                    }

                    public static int StripBlock(string s) => s.Length;
                    public static int StripStatic(string raw) => raw.Length;
                    public static int StripThis(string s) => s.Length;

                    extension(ref DateTime when)
                    {
                        public int Decade => when.Year / 10;
                    }
                }
            }
            """);

        Assert.True(MemberChange(diff, "Demo.Ext", "Flip", ApiChangeKind.Removed).Breaking);
        Assert.False(MemberChange(diff, "Demo.Ext", "Flip", ApiChangeKind.Added).Breaking);

        AssertReason(MemberChange(diff, "Demo.Ext", "Moved"), "extension receiver changed from string to int", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Ext", "StripBlock"), "no longer an extension method", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Ext", "StripStatic"), "no longer a static extension method", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Ext", "StripThis"), "no longer an extension method", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Ext", "Decade"), "extension receiver modifier changed from 'in' to 'ref'", breaking: true);
    }

    [Fact]
    public void ProtectedNestedInterface_IsIncludedInInterfaceDiff()
    {
        var diff = Compare(
            """
            namespace Demo
            {
                public class Outer
                {
                    protected interface IInner { }
                    public class Impl : IInner { }
                }
            }
            """,
            """
            namespace Demo
            {
                public class Outer
                {
                    protected interface IInner { }
                    public class Impl { }
                }
            }
            """);

        AssertReason(TypeChange(diff, "Demo.Outer+Impl"), "no longer implements Demo.Outer+IInner", breaking: true);
    }

    [Fact]
    public void MissingDependency_DoesNotDropInheritedOrSiblingMembers_AndEmitsWarnings()
    {
        var depPath = Emit("Missing.Dep", "namespace Dep { public class Secret { } }");
        var depRef = MetadataReference.CreateFromFile(depPath);

        var leftPath = Emit("Demo.App", """
            namespace Demo
            {
                public class Base
                {
                    private Dep.Secret? PrivateDep() => null;
                    public void Kept() { }
                }

                public class Derived : Base
                {
                    public new void Kept() { }
                }

                public class Partial
                {
                    public Dep.Secret? Broken() => null;
                    public void Good() { }
                }
            }
            """, depRef);

        var rightPath = Emit("Demo.App", """
            namespace Demo
            {
                public class Base
                {
                    private Dep.Secret? PrivateDep() => null;
                    public void Kept() { }
                }

                public class Derived : Base { }

                public class Partial
                {
                    public Dep.Secret? Broken() => null;
                }
            }
            """, depRef);

        // Compare without depPath's directory so Missing.Dep cannot be resolved.
        var diff = new ApiDiffService(Contexts).Compare(leftPath, null, rightPath, null);

        var kept = MemberChange(diff, "Demo.Derived", "Kept", ApiChangeKind.Removed);
        Assert.False(kept.Breaking);
        AssertReason(kept, "still inherited from a base type", breaking: false);

        var good = MemberChange(diff, "Demo.Partial", "Good", ApiChangeKind.Removed);
        Assert.True(good.Breaking);

        Assert.Contains(diff.Warnings, w => w.Contains("Demo.Partial.Broken", StringComparison.Ordinal));
    }

    [Fact]
    public void InheritedReplacement_RejectsIncompatibleModifiersInitOptionalParamsReadonlyVirtualityAndConstraints()
    {
        var diff = Compare(
            """
            namespace Demo
            {
                public class Base
                {
                    public void ByRef(in int x) { }
                    public string Prop { get; init; } = "";
                    public void Opt(int x) { }
                    public void VarArgs(int[] xs) { }
                    public readonly int Field = 1;
                    public void NonVirt() { }
                    public void Constrained<T>(T value) where T : class { }
                }

                public class Derived : Base
                {
                    public new void ByRef(ref int x) { }
                    public new string Prop { get; set; } = "";
                    public new void Opt(int x = 1) { }
                    public new void VarArgs(params int[] xs) { }
                    public new int Field = 1;
                    public new virtual void NonVirt() { }
                    public new void Constrained<T>(T value) { }
                }
            }
            """,
            """
            namespace Demo
            {
                public class Base
                {
                    public void ByRef(in int x) { }
                    public string Prop { get; init; } = "";
                    public void Opt(int x) { }
                    public void VarArgs(int[] xs) { }
                    public readonly int Field = 1;
                    public void NonVirt() { }
                    public void Constrained<T>(T value) where T : class { }
                }

                public class Derived : Base { }
            }
            """);

        foreach (var member in new[] { "ByRef", "Prop", "Opt", "VarArgs", "Field", "NonVirt", "Constrained" })
        {
            var change = MemberChange(diff, "Demo.Derived", member, ApiChangeKind.Removed);
            Assert.True(change.Breaking, $"Expected removing Derived.{member} to be breaking when Base.{member} is incompatible.");
        }
    }

    [Fact]
    public void DerivedClass_SetsRequiredMembersRemoved_AndRequiredOrIncompatibleOverridesAdded_AreBreaking()
    {
        var diff = Compare(
            """
            using System.Diagnostics.CodeAnalysis;

            namespace Demo
            {
                public class Base
                {
                    public required string Name { get; set; }
                    public virtual string Label { get; set; } = "";
                    public virtual void Run(int retries = 3) { }
                }

                public class Derived : Base
                {
                    [SetsRequiredMembers]
                    public Derived() => Name = "default";
                }
            }
            """,
            """
            namespace Demo
            {
                public class Base
                {
                    public required string Name { get; set; }
                    public virtual string Label { get; set; } = "";
                    public virtual void Run(int retries = 3) { }
                }

                public class Derived : Base
                {
                    public Derived() => Name = "default";
                    public required override string Label { get; set; }
                    public override void Run(int retries) { }
                }
            }
            """);

        AssertReason(MemberChange(diff, "Demo.Derived", ".ctor"), "no longer sets required members", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Derived", "Label", ApiChangeKind.Added), "required member added", breaking: true);
        AssertReason(MemberChange(diff, "Demo.Derived", "Run", ApiChangeKind.Added), "no longer optional", breaking: true);
    }

    [Fact]
    public void UnresolvableInterface_EmitsWarning()
    {
        var depPath = Emit("Missing.Iface", "namespace Dep { public interface IExternal { } }");
        var depRef = MetadataReference.CreateFromFile(depPath);

        var leftPath = Emit("Demo.IfaceApp", """
            namespace Demo
            {
                public interface ILocal { }
                public class Host : Dep.IExternal, ILocal { }
            }
            """, depRef);

        var rightPath = Emit("Demo.IfaceApp", """
            namespace Demo
            {
                public interface ILocal { }
                public class Host : Dep.IExternal { }
            }
            """, depRef);

        var diff = new ApiDiffService(Contexts).Compare(leftPath, null, rightPath, null);

        Assert.Contains(diff.Warnings, w => w.Contains("interfaces", StringComparison.Ordinal) && w.Contains("Demo.Host", StringComparison.Ordinal));
    }
}
