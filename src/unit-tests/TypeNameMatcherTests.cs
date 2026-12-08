using System.Collections.Generic;
using Sherlock.MCP.Runtime;

namespace Sherlock.MCP.Tests;

public class TypeNameMatcherTests
{
    [Fact]
    public void Matches_SimpleName() =>
        Assert.True(TypeNameMatcher.Matches(typeof(string), "String"));

    [Fact]
    public void Matches_FullName() =>
        Assert.True(TypeNameMatcher.Matches(typeof(string), "System.String"));

    [Fact]
    public void Matches_BuiltInAlias() =>
        Assert.True(TypeNameMatcher.Matches(typeof(int), "int"));

    [Fact]
    public void Matches_BuiltInAlias_Bool() =>
        Assert.True(TypeNameMatcher.Matches(typeof(bool), "bool"));

    [Fact]
    public void Matches_OpenGeneric_BareName() =>
        Assert.True(TypeNameMatcher.Matches(typeof(List<>), "List"));

    [Fact]
    public void Matches_ConstructedGeneric_BareName() =>
        Assert.True(TypeNameMatcher.Matches(typeof(List<int>), "List"));

    [Fact]
    public void Matches_ConstructedGeneric_AngleBracketOpen() =>
        Assert.True(TypeNameMatcher.Matches(typeof(List<int>), "List<>"));

    [Fact]
    public void Matches_ConstructedGeneric_AngleBracketWithTypeParam() =>
        Assert.True(TypeNameMatcher.Matches(typeof(List<int>), "List<T>"));

    [Fact]
    public void Matches_ConstructedGeneric_BacktickArity() =>
        Assert.True(TypeNameMatcher.Matches(typeof(List<int>), "List`1"));

    [Fact]
    public void Matches_ConstructedGeneric_FullNameWithArity() =>
        Assert.True(TypeNameMatcher.Matches(typeof(List<int>), "System.Collections.Generic.List`1"));

    [Fact]
    public void Matches_NestedType_PlusSeparator() =>
        Assert.True(TypeNameMatcher.Matches(typeof(Outer.Inner), "Outer+Inner"));

    [Fact]
    public void Matches_NestedType_DotSeparator() =>
        Assert.True(TypeNameMatcher.Matches(typeof(Outer.Inner), "Outer.Inner"));

    [Fact]
    public void Matches_Array_UnwrapsToElement() =>
        Assert.True(TypeNameMatcher.Matches(typeof(int[]), "int"));

    [Fact]
    public void Matches_MultiDimArray_UnwrapsToElement() =>
        Assert.True(TypeNameMatcher.Matches(typeof(string[,]), "String"));

    [Fact]
    public void Matches_ByRef_UnwrapsToElement()
    {
        var byRefInt = typeof(int).MakeByRefType();
        Assert.True(TypeNameMatcher.Matches(byRefInt, "int"));
    }

    [Fact]
    public void Matches_Pointer_UnwrapsToElement()
    {
        var ptrInt = typeof(int).MakePointerType();
        Assert.True(TypeNameMatcher.Matches(ptrInt, "Int32"));
    }

    [Fact]
    public void Matches_Nullable_QuestionMarkSyntax() =>
        Assert.True(TypeNameMatcher.Matches(typeof(int?), "int?"));

    [Fact]
    public void Matches_Nullable_ExplicitNullableSyntax() =>
        Assert.True(TypeNameMatcher.Matches(typeof(int?), "Nullable<int>"));

    [Fact]
    public void Matches_Nullable_BareName() =>
        Assert.True(TypeNameMatcher.Matches(typeof(int?), "Nullable"));

    [Fact]
    public void Matches_AssemblyQualifiedName_Stripped() =>
        Assert.True(TypeNameMatcher.Matches(
            typeof(List<int>),
            "System.Collections.Generic.List`1, System.Private.CoreLib, Version=7.0.0.0"));

    [Fact]
    public void Matches_GenericParameter_AlwaysFalse()
    {
        var listOpen = typeof(List<>);
        var tParam = listOpen.GetGenericArguments()[0];
        Assert.False(TypeNameMatcher.Matches(tParam, "T"));
        Assert.False(TypeNameMatcher.Matches(tParam, "int"));
    }

    [Fact]
    public void Matches_CaseSensitive_Strict()
    {
        Assert.False(TypeNameMatcher.Matches(typeof(string), "STRING", caseSensitive: true));
        Assert.True(TypeNameMatcher.Matches(typeof(string), "String", caseSensitive: true));
    }

    [Fact]
    public void Matches_CaseInsensitive_Default()
    {
        Assert.True(TypeNameMatcher.Matches(typeof(string), "STRING"));
        Assert.True(TypeNameMatcher.Matches(typeof(string), "string"));
    }

    [Fact]
    public void Matches_NullCandidate_False() =>
        Assert.False(TypeNameMatcher.Matches((Type?)null, "int"));

    [Fact]
    public void Matches_NullOrEmptyUserName_False()
    {
        Assert.False(TypeNameMatcher.Matches(typeof(int), null));
        Assert.False(TypeNameMatcher.Matches(typeof(int), ""));
        Assert.False(TypeNameMatcher.Matches(typeof(int), "   "));
    }

    [Fact]
    public void Matches_DifferentType_False()
    {
        Assert.False(TypeNameMatcher.Matches(typeof(int), "string"));
        Assert.False(TypeNameMatcher.Matches(typeof(List<int>), "Dictionary"));
    }

    [Fact]
    public void Matches_NestedGeneric_DoesNotMatchOuterName()
    {
        Assert.False(TypeNameMatcher.Matches(typeof(Dictionary<string, int>.Enumerator), "Dictionary"));
        Assert.False(TypeNameMatcher.Matches(typeof(Dictionary<,>.Enumerator), "Dictionary"));
        Assert.False(CompiledTypeNameMatcher.Compile("Dictionary").Matches("System.Collections.Generic.Dictionary`2+Enumerator"));
    }

    [Theory]
    [InlineData("Dictionary.Enumerator")]
    [InlineData("Dictionary+Enumerator")]
    [InlineData("Dictionary`2+Enumerator")]
    [InlineData("Dictionary`2.Enumerator")]
    [InlineData("Dictionary<string, int>.Enumerator")]
    [InlineData("Dictionary<string, int>+Enumerator")]
    [InlineData("Dictionary<,>.Enumerator")]
    [InlineData("System.Collections.Generic.Dictionary<string, int>.Enumerator")]
    [InlineData("Enumerator")]
    public void Matches_NestedGeneric_MatchesNestedForms(string userName)
    {
        var matcher = TypeNameMatcher.Compile(userName);

        Assert.True(matcher.Matches(typeof(Dictionary<string, int>.Enumerator)));
        Assert.True(matcher.Matches(typeof(Dictionary<,>.Enumerator)));
        Assert.True(matcher.Matches("System.Collections.Generic.Dictionary`2+Enumerator"));
        Assert.True(matcher.Matches("System.Collections.Generic.Dictionary<System.String, System.Int32>+Enumerator"));
    }

    [Fact]
    public void Matches_NestedGeneric_RejectsWrongOuterOrArity()
    {
        Assert.False(TypeNameMatcher.Matches(typeof(Dictionary<string, int>.Enumerator), "List.Enumerator"));
        Assert.False(TypeNameMatcher.Matches(typeof(Dictionary<string, int>.Enumerator), "Dictionary<string>.Enumerator"));
        Assert.False(CompiledTypeNameMatcher.Compile("Dictionary<string>.Enumerator").Matches("System.Collections.Generic.Dictionary`2+Enumerator"));
    }

    [Fact]
    public void Matches_MultiArgGeneric_PreservesCommasInsideAnglesAndChecksArity()
    {
        Assert.True(TypeNameMatcher.Matches(typeof(Dictionary<string, int>), "Dictionary<string, int>"));
        Assert.True(TypeNameMatcher.Matches(typeof(Dictionary<string, int>), "Dictionary<,>"));
        Assert.True(TypeNameMatcher.Matches(typeof(Dictionary<string, int>), "Dictionary<string, int>, System.Collections"));
        Assert.False(TypeNameMatcher.Matches(typeof(Dictionary<string, int>), "Dictionary<string>"));
        Assert.False(TypeNameMatcher.Matches(typeof(Dictionary<string, int>), "Dictionary`1"));

        var metadataMatcher = TypeNameMatcher.Compile("Dictionary<string, int>");
        Assert.True(metadataMatcher.Matches("System.Collections.Generic.Dictionary`2"));
        Assert.False(metadataMatcher.Matches("System.Collections.Generic.List`1"));

        var nestedArgMatcher = TypeNameMatcher.Compile("List<Dictionary<string, int>>");
        Assert.True(nestedArgMatcher.Matches(typeof(List<Dictionary<string, int>>)));
        Assert.True(nestedArgMatcher.Matches("System.Collections.Generic.List`1"));
    }

    [Fact]
    public void Matches_BuiltInAliases_ScopedToSystemNamespaceOnly()
    {
        Assert.False(TypeNameMatcher.Matches(typeof(ShadowTypes.String), "string"));
        Assert.False(TypeNameMatcher.Matches(typeof(ShadowTypes.String), "string", caseSensitive: true));
        Assert.True(TypeNameMatcher.Matches(typeof(ShadowTypes.String), "String"));
        Assert.False(TypeNameMatcher.Matches(typeof(ShadowTypes.Int32), "int"));
        Assert.False(TypeNameMatcher.Matches(typeof(ShadowTypes.Int32), "INT"));
        Assert.True(TypeNameMatcher.Matches(typeof(ShadowTypes.Int32), "Int32"));
        Assert.True(TypeNameMatcher.Matches(typeof(int), "INT"));

        var stringMatcher = TypeNameMatcher.Compile("string");
        Assert.True(stringMatcher.Matches("System.String"));
        Assert.False(stringMatcher.Matches("MyApp.String"));
        Assert.False(stringMatcher.Matches("Outer.System.String"));
        Assert.False(stringMatcher.Matches("System+String"));
    }

    [Fact]
    public void Matches_NullableShorthand_OnlyMatchesMatchingNullable()
    {
        var intNullable = TypeNameMatcher.Compile("int?");

        Assert.True(intNullable.Matches(typeof(int?)));
        Assert.True(intNullable.Matches(typeof(int?[])));
        Assert.False(intNullable.Matches(typeof(int)));
        Assert.False(intNullable.Matches(typeof(double?)));
        Assert.False(intNullable.Matches(typeof(Nullable<>)));

        Assert.True(intNullable.Matches("System.Nullable`1"));
        Assert.True(intNullable.Matches("System.Nullable<System.Int32>"));
        Assert.False(intNullable.Matches("System.Int32"));
        Assert.False(intNullable.Matches("System.Nullable<System.Double>"));

        var nestedNullable = TypeNameMatcher.Compile("int??");
        Assert.False(nestedNullable.IsValid);
        Assert.False(nestedNullable.Matches(typeof(int?)));
        Assert.False(nestedNullable.Matches("System.Nullable`1"));
    }

    [Fact]
    public void FriendlyName_NestedGenerics_DistributesArgumentsPerSegment()
    {
        Assert.Equal("Dictionary<string, int>.Enumerator", TypeNameFormatter.FriendlyName(typeof(Dictionary<string, int>.Enumerator)));
        Assert.Equal("Dictionary<TKey, TValue>.Enumerator", TypeNameFormatter.FriendlyName(typeof(Dictionary<,>.Enumerator)));
        Assert.Equal("Dictionary<string, int>.Enumerator[]", TypeNameFormatter.FriendlyName(typeof(Dictionary<string, int>.Enumerator[])));
        Assert.Equal("MatcherGenericOuter<int>.GenericInner<string>", TypeNameFormatter.FriendlyName(typeof(MatcherGenericOuter<int>.GenericInner<string>)));
        Assert.Equal("MatcherGenericOuter<int>.PlainInner", TypeNameFormatter.FriendlyName(typeof(MatcherGenericOuter<int>.PlainInner)));
    }
}

public static class ShadowTypes
{
    public sealed class String { }

    public sealed class Int32 { }
}

public class MatcherGenericOuter<T>
{
    public class GenericInner<U> { }

    public class PlainInner { }
}
