namespace Sherlock.MCP.Runtime.ApiDiff;

internal static class ApiSurfaceComparer
{
    public static IReadOnlyList<ApiChange> Compare(
        IReadOnlyDictionary<string, ApiTypeSurface> left,
        IReadOnlyDictionary<string, ApiTypeSurface> right,
        CancellationToken cancellationToken)
    {
        var changes = new List<ApiChange>();
        foreach (var (key, leftType) in left)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!right.TryGetValue(key, out var rightType))
            {
                changes.Add(TypeChange(ApiChangeKind.Removed, leftType, leftType.Signature, null, [new("type removed or no longer visible", Breaking: true)]));
                continue;
            }
            var reasons = TypeReasons(leftType, rightType);
            if (reasons.Count > 0)
                changes.Add(TypeChange(ApiChangeKind.Changed, rightType, leftType.Signature, rightType.Signature, reasons));
            if (leftType.Members != null && rightType.Members != null)
                CompareMembers(leftType, rightType, changes, cancellationToken);
        }

        foreach (var (key, rightType) in right)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!left.ContainsKey(key))
                changes.Add(TypeChange(ApiChangeKind.Added, rightType, null, rightType.Signature, []));
        }

        return changes
            .OrderBy(change => change.TypeName, StringComparer.Ordinal)
            .ThenBy(change => change.Scope)
            .ThenBy(change => change.MemberKind, StringComparer.Ordinal)
            .ThenBy(change => change.MemberName, StringComparer.Ordinal)
            .ThenBy(change => change.RightSignature ?? change.LeftSignature, StringComparer.Ordinal)
            .ToArray();
    }

    private static ApiChange TypeChange(
        ApiChangeKind kind, ApiTypeSurface type, string? leftSignature, string? rightSignature, IReadOnlyList<ApiChangeReason> reasons) =>
        new(ApiChangeScope.Type, kind, reasons.Any(r => r.Breaking), type.DisplayName, null, null, leftSignature, rightSignature, reasons);

    private static ApiChange MemberChange(
        ApiChangeKind kind, ApiTypeSurface type, ApiMemberSurface member, string? leftSignature, string? rightSignature,
        IReadOnlyList<ApiChangeReason> reasons) =>
        new(ApiChangeScope.Member, kind, reasons.Any(r => r.Breaking), type.DisplayName, member.Kind, member.Name, leftSignature, rightSignature, reasons);

    private static List<ApiChangeReason> TypeReasons(ApiTypeSurface left, ApiTypeSurface right)
    {
        var reasons = new List<ApiChangeReason>();
        if (left.Kind != right.Kind)
            reasons.Add(new($"kind changed from {left.Kind} to {right.Kind}", Breaking: true));
        AddVisibilityReason(reasons, left.Visibility, right.Visibility);

        if (left.Kind == "class" && right.Kind == "class")
            AddClassModifierReasons(reasons, left, right);
        if (left.Kind == "struct" && right.Kind == "struct")
            AddStructModifierReasons(reasons, left, right);
        if (left.Kind == "enum" && right.Kind == "enum"
            && left.EnumUnderlyingType != null && right.EnumUnderlyingType != null
            && left.EnumUnderlyingType != right.EnumUnderlyingType)
        {
            reasons.Add(new($"enum underlying type changed from {left.EnumUnderlyingTypeDisplay} to {right.EnumUnderlyingTypeDisplay}", Breaking: true));
        }

        if (left.UnionCases != null && right.UnionCases != null)
            AddUnionCaseReasons(reasons, left.UnionCases, right.UnionCases);
        if (left.ClosedDerivedTypes != null && right.ClosedDerivedTypes != null)
            AddClosedDerivedTypeReasons(reasons, left.ClosedDerivedTypes, right.ClosedDerivedTypes);

        if (left.BaseTypes != null && right.BaseTypes != null)
        {
            reasons.AddRange(left.BaseTypes.Except(right.BaseTypes).Select(b => new ApiChangeReason($"no longer derives from {b}", Breaking: true)));
            reasons.AddRange(right.BaseTypes.Except(left.BaseTypes).Select(b => new ApiChangeReason($"now derives from {b}", Breaking: false)));
        }
        if (left.Interfaces != null && right.Interfaces != null)
        {
            reasons.AddRange(left.Interfaces.Except(right.Interfaces).Select(i => new ApiChangeReason($"no longer implements {i}", Breaking: true)));
            reasons.AddRange(right.Interfaces.Except(left.Interfaces).Select(i => new ApiChangeReason($"now implements {i}", Breaking: false)));
        }
        AddGenericVarianceReasons(reasons, left.GenericVariances, right.GenericVariances);
        AddConstraintComparison(reasons, left.Constraints, right.Constraints, left.AllowByRefLike, right.AllowByRefLike, "generic constraint");
        return reasons;
    }

    private static void AddClassModifierReasons(List<ApiChangeReason> reasons, ApiTypeSurface left, ApiTypeSurface right)
    {
        if (left.IsStatic != right.IsStatic)
        {
            reasons.Add(right.IsStatic ? new("became static", Breaking: true) : new("no longer static", Breaking: false));
            return;
        }
        if (left.IsStatic) return;
        if (!left.IsClosed && right.IsClosed)
        {
            reasons.Add(new("became closed; only the derived types it lists can inherit from it, and it can no longer be instantiated", Breaking: true));
            return;
        }
        if (left.IsClosed && !right.IsClosed)
            reasons.Add(new("no longer closed; switches over it are no longer exhaustive without a default arm", Breaking: true));
        if (left.IsSealed != right.IsSealed)
            reasons.Add(right.IsSealed ? new("became sealed", Breaking: left.IsExtensible) : new("no longer sealed", Breaking: false));
        if (left.IsAbstract != right.IsAbstract)
            reasons.Add(right.IsAbstract ? new("became abstract", Breaking: left.HasPublicConstructor) : new("no longer abstract", Breaking: false));
    }

    private static void AddStructModifierReasons(List<ApiChangeReason> reasons, ApiTypeSurface left, ApiTypeSurface right)
    {
        if (left.IsRefStruct != right.IsRefStruct)
            reasons.Add(right.IsRefStruct ? new("became a ref struct", Breaking: true) : new("no longer a ref struct", Breaking: false));
        if (left.IsReadOnlyStruct != right.IsReadOnlyStruct)
            reasons.Add(right.IsReadOnlyStruct ? new("became readonly", Breaking: false) : new("no longer readonly", Breaking: true));
    }

    private static void AddGenericVarianceReasons(
        List<ApiChangeReason> reasons,
        IReadOnlyDictionary<int, ApiGenericVariance> left,
        IReadOnlyDictionary<int, ApiGenericVariance> right)
    {
        foreach (var (pos, before) in left)
        {
            if (!right.TryGetValue(pos, out var after) || before.Variance == after.Variance) continue;
            if (before.Variance.Length == 0)
            {
                var label = after.Variance == "out" ? "covariant (out)" : "contravariant (in)";
                reasons.Add(new($"generic parameter {after.Name} became {label}", Breaking: false));
            }
            else if (after.Variance.Length == 0)
            {
                var label = before.Variance == "out" ? "covariant (out)" : "contravariant (in)";
                reasons.Add(new($"generic parameter {after.Name} is no longer {label}", Breaking: true));
            }
            else
            {
                reasons.Add(new($"generic parameter {after.Name} variance changed from '{before.Variance}' to '{after.Variance}'", Breaking: true));
            }
        }
    }

    private static void AddUnionCaseReasons(
        List<ApiChangeReason> reasons, IReadOnlyList<ApiTypeReference> left, IReadOnlyList<ApiTypeReference> right)
    {
        reasons.AddRange(Missing(right, left).Select(c => new ApiChangeReason($"union case {c.Display} added; exhaustive switches no longer cover it", Breaking: true)));
        reasons.AddRange(Missing(left, right).Select(c => new ApiChangeReason($"union case {c.Display} removed", Breaking: true)));
    }

    private static void AddClosedDerivedTypeReasons(
        List<ApiChangeReason> reasons, IReadOnlyList<ApiTypeReference> left, IReadOnlyList<ApiTypeReference> right)
    {
        reasons.AddRange(Missing(right, left).Select(d => new ApiChangeReason($"derived type {d.Display} added to the closed hierarchy; exhaustive switches no longer cover it", Breaking: true)));
        reasons.AddRange(Missing(left, right).Select(d => new ApiChangeReason($"derived type {d.Display} removed from the closed hierarchy", Breaking: true)));
    }

    private static IEnumerable<ApiTypeReference> Missing(IReadOnlyList<ApiTypeReference> source, IReadOnlyList<ApiTypeReference> other) =>
        source.ExceptBy(other.Select(o => o.Identity), s => s.Identity, StringComparer.Ordinal);

    private static void AddVisibilityReason(List<ApiChangeReason> reasons, int left, int right)
    {
        if (right < left)
            reasons.Add(new($"accessibility reduced from {ApiVisibility.Name(left)} to {ApiVisibility.Name(right)}", Breaking: true));
        else if (right > left)
            reasons.Add(new($"accessibility increased from {ApiVisibility.Name(left)} to {ApiVisibility.Name(right)}", Breaking: false));
    }

    private static void CompareMembers(
        ApiTypeSurface leftType, ApiTypeSurface rightType, List<ApiChange> changes, CancellationToken cancellationToken)
    {
        foreach (var (identity, left) in leftType.Members!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!rightType.Members!.TryGetValue(identity, out var right))
            {
                if (IsSubsumedByClosing(leftType, rightType, left)) continue;
                if (IsPlainOverrideOfInherited(rightType, left)
                    && IsCompatibleReplacement(leftType, rightType, rightType.InheritedMembers![left.Identity], left))
                    continue;
                changes.Add(MemberChange(ApiChangeKind.Removed, rightType, left, left.FormatSignature(), null, [RemovedMemberReason(leftType, rightType, left)]));
                continue;
            }
            var reasons = MemberReasons(leftType, rightType, left, right);
            if (reasons.Count > 0)
                changes.Add(MemberChange(ApiChangeKind.Changed, rightType, right, left.FormatSignature(), right.FormatSignature(), reasons));
        }

        foreach (var (identity, right) in rightType.Members!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (leftType.Members.ContainsKey(identity)) continue;
            if (IsPlainOverrideOfInherited(leftType, right) && IsPlainOverrideOfInherited(rightType, right)) continue;
            changes.Add(MemberChange(ApiChangeKind.Added, rightType, right, null, right.FormatSignature(), AddedMemberReasons(leftType, rightType, right)));
        }
    }

    private static bool IsSubsumedByClosing(ApiTypeSurface leftType, ApiTypeSurface rightType, ApiMemberSurface member) =>
        !leftType.IsClosed && rightType.IsClosed
        && (member.Kind == "constructor" || (member.Visibility == ApiVisibility.Protected && !rightType.ExposesProtected));

    private static bool IsPlainOverrideOfInherited(ApiTypeSurface type, ApiMemberSurface member) =>
        member.IsOverride
        && !member.IsSealed
        && !member.IsAbstract
        && !member.IsRequired
        && type.InheritedMembers?.GetValueOrDefault(member.Identity) is { } inherited
        && inherited.Visibility == member.Visibility
        && inherited.ValueType == member.ValueType
        && inherited.IsStatic == member.IsStatic
        && ParametersCompatibleWithBase(inherited.Parameters, member.Parameters);

    private static bool ParametersCompatibleWithBase(IReadOnlyList<ApiParameter> inherited, IReadOnlyList<ApiParameter> derived)
    {
        if (inherited.Count != derived.Count) return false;
        for (var i = 0; i < inherited.Count; i++)
        {
            if (inherited[i].Modifier != derived[i].Modifier) return false;
            if (inherited[i].IsParams && !derived[i].IsParams) return false;
            if (inherited[i].IsOptional && !derived[i].IsOptional) return false;
        }
        return true;
    }

    private static ApiChangeReason RemovedMemberReason(ApiTypeSurface leftType, ApiTypeSurface rightType, ApiMemberSurface member) =>
        rightType.InheritedMembers?.GetValueOrDefault(member.Identity) is { } inherited
        && IsCompatibleReplacement(leftType, rightType, inherited, member)
            ? new("no longer declared here but still inherited from a base type; callers are unaffected", Breaking: false)
            : new("member removed or no longer visible", Breaking: true);

    private static bool IsCompatibleReplacement(
        ApiTypeSurface leftType, ApiTypeSurface rightType, ApiInheritedMember inherited, ApiMemberSurface member)
    {
        if (inherited.Visibility < member.Visibility
            || inherited.ValueType != member.ValueType
            || inherited.IsStatic != member.IsStatic
            || inherited.GetterVisibility < member.GetterVisibility
            || inherited.SetterVisibility < member.SetterVisibility)
            return false;

        if (member.SetterVisibility > ApiVisibility.None && !member.IsInitOnly && inherited.IsInitOnly)
            return false;

        if (member.Kind == "field")
        {
            if (inherited.IsConst != member.IsConst) return false;
            if (!member.IsReadOnly && inherited.IsReadOnly) return false;
        }

        if (!member.IsRequired && inherited.IsRequired)
            return false;

        if (leftType.ExposesProtected && member.IsVirtual && !inherited.IsVirtual)
            return false;

        if (rightType.IsExtensible && !member.IsAbstract && inherited.IsAbstract)
            return false;

        if (inherited.Parameters.Count != member.Parameters.Count)
            return false;

        for (var i = 0; i < member.Parameters.Count; i++)
        {
            var before = member.Parameters[i];
            var after = inherited.Parameters[i];
            if (before.Modifier != after.Modifier) return false;
            if (before.IsParams && !after.IsParams) return false;
            if (before.IsOptional && !after.IsOptional) return false;
        }

        if (inherited.Constraints != null)
        {
            var memberConstraints = member.Constraints ?? new Dictionary<string, string>();
            foreach (var key in inherited.Constraints.Keys)
            {
                if (!memberConstraints.ContainsKey(key) && !IsConstraintImplied(key, memberConstraints))
                    return false;
            }
        }

        if (member.AllowByRefLike != null)
        {
            var inheritedAllow = inherited.AllowByRefLike ?? new Dictionary<string, string>();
            foreach (var key in member.AllowByRefLike.Keys)
            {
                if (!inheritedAllow.ContainsKey(key))
                    return false;
            }
        }

        return true;
    }

    private static List<ApiChangeReason> AddedMemberReasons(ApiTypeSurface leftType, ApiTypeSurface rightType, ApiMemberSurface member)
    {
        var reasons = new List<ApiChangeReason>();
        if (member.IsAbstract)
        {
            if (rightType.Kind == "interface")
                reasons.Add(new("abstract member added to an interface; implementers must add it", Breaking: true));
            else if (rightType.IsExtensible)
                reasons.Add(new("abstract member added to an inheritable class; derived classes must override it", Breaking: true));
        }
        if (member.IsOverride && member.IsSealed && leftType.ExposesProtected)
            reasons.Add(new("sealed override added; derived classes can no longer override it", Breaking: true));
        if (member.IsRequired && (rightType.Kind == "struct" || rightType.HasPublicConstructor || rightType.IsExtensible))
            reasons.Add(new("required member added; callers constructing this type must set it", Breaking: true));
        if (member.IsOverride && leftType.InheritedMembers?.GetValueOrDefault(member.Identity) is { } inherited)
            AddOverrideParameterBreakingReasons(reasons, inherited.Parameters, member.Parameters);
        return reasons;
    }

    private static void AddOverrideParameterBreakingReasons(
        List<ApiChangeReason> reasons, IReadOnlyList<ApiParameter> inherited, IReadOnlyList<ApiParameter> derived)
    {
        var count = Math.Min(inherited.Count, derived.Count);
        for (var i = 0; i < count; i++)
        {
            var before = inherited[i];
            var after = derived[i];
            if (before.Modifier != after.Modifier)
                reasons.Add(new($"override parameter {after.Name} modifier changed from '{before.Modifier}' to '{after.Modifier}'", Breaking: true));
            if (before.IsParams && !after.IsParams)
                reasons.Add(new($"override parameter {after.Name} is no longer params; callers passing separate arguments break", Breaking: true));
            if (before.IsOptional && !after.IsOptional)
                reasons.Add(new($"override parameter {after.Name} is no longer optional", Breaking: true));
        }
    }

    private static List<ApiChangeReason> MemberReasons(
        ApiTypeSurface leftType, ApiTypeSurface rightType, ApiMemberSurface left, ApiMemberSurface right)
    {
        var reasons = new List<ApiChangeReason>();
        if (left.Kind != "property")
            AddVisibilityReason(reasons, left.Visibility, right.Visibility);
        if (left.ValueType != right.ValueType)
            reasons.Add(new($"{ValueTypeLabel(left.Kind)} changed from {left.FormatValueTypeDisplay()} to {right.FormatValueTypeDisplay()}", Breaking: true));
        if (left.IsStatic != right.IsStatic)
            reasons.Add(new(right.IsStatic ? "became static" : "became an instance member", Breaking: true));
        AddVirtualityReasons(reasons, leftType, rightType, left, right);
        AddFieldReasons(reasons, rightType, left, right);
        AddRequiredReasons(reasons, rightType, left, right);
        AddAccessorReasons(reasons, leftType, rightType, left, right);
        AddExtensionReasons(reasons, left, right);
        AddParameterReasons(reasons, left, right);
        AddConstraintReasons(reasons, left, right);
        return reasons;
    }

    private static string ValueTypeLabel(string kind) => kind switch
    {
        "method" => "return type",
        "property" => "property type",
        "field" => "field type",
        "event" => "event handler type",
        _ => "type"
    };

    private static void AddVirtualityReasons(
        List<ApiChangeReason> reasons, ApiTypeSurface leftType, ApiTypeSurface rightType, ApiMemberSurface left, ApiMemberSurface right)
    {
        if (rightType.Kind == "interface")
        {
            if (!left.IsAbstract && right.IsAbstract)
                reasons.Add(new("default implementation removed; implementers must provide it", Breaking: true));
            return;
        }
        if (left.IsOverride && !right.IsOverride)
            reasons.Add(new("no longer overrides base member; hides it instead", Breaking: true));

        if (!left.IsAbstract && right.IsAbstract)
            reasons.Add(new("became abstract", Breaking: leftType.IsExtensible));
        else if (left.IsAbstract && !right.IsAbstract)
            reasons.Add(new("no longer abstract", Breaking: false));

        if (left.IsOverride && right.IsOverride && left.IsSealed != right.IsSealed)
        {
            reasons.Add(right.IsSealed
                ? new("override became sealed; overrides break", Breaking: leftType.ExposesProtected)
                : new("override is no longer sealed", Breaking: false));
        }
        else if (left.IsVirtual && !right.IsVirtual)
        {
            reasons.Add(new("no longer virtual; overrides break", Breaking: leftType.ExposesProtected));
        }
        else if (!left.IsVirtual && right.IsVirtual && !right.IsAbstract)
        {
            reasons.Add(new("became virtual", Breaking: false));
        }
    }

    private static void AddFieldReasons(List<ApiChangeReason> reasons, ApiTypeSurface type, ApiMemberSurface left, ApiMemberSurface right)
    {
        if (left.Kind != "field") return;
        if (left.IsConst != right.IsConst)
        {
            reasons.Add(new(right.IsConst ? "became const" : "no longer const", Breaking: true));
            return;
        }
        if (!left.IsReadOnly && right.IsReadOnly)
            reasons.Add(new("became readonly", Breaking: true));
        else if (left.IsReadOnly && !right.IsReadOnly)
            reasons.Add(new("no longer readonly", Breaking: false));
        if (left.IsConst && left.ConstantValue != right.ConstantValue)
            reasons.Add(type.Kind == "enum"
                ? new($"enum value changed from {left.ConstantValue} to {right.ConstantValue}", Breaking: true)
                : new($"constant value changed from {left.ConstantValue} to {right.ConstantValue}; compiled callers keep the old value", Breaking: false));
    }

    private static void AddRequiredReasons(List<ApiChangeReason> reasons, ApiTypeSurface rightType, ApiMemberSurface left, ApiMemberSurface right)
    {
        if (left.IsRequired != right.IsRequired)
        {
            reasons.Add(right.IsRequired
                ? new("became required; object initializers must set it", Breaking: true)
                : new("no longer required", Breaking: false));
        }
        if (left.Kind == "constructor" && left.SetsRequiredMembers && !right.SetsRequiredMembers && rightType.HasRequiredMembers)
            reasons.Add(new("constructor no longer sets required members", Breaking: true));
    }

    private static void AddAccessorReasons(
        List<ApiChangeReason> reasons, ApiTypeSurface leftType, ApiTypeSurface rightType, ApiMemberSurface left, ApiMemberSurface right)
    {
        if (left.Kind != "property") return;
        var leftGetter = EffectiveAccessorVisibility(leftType, left, left.GetterVisibility, isGetter: true);
        var rightGetter = EffectiveAccessorVisibility(rightType, right, right.GetterVisibility, isGetter: true);
        var leftSetter = EffectiveAccessorVisibility(leftType, left, left.SetterVisibility, isGetter: false);
        var rightSetter = EffectiveAccessorVisibility(rightType, right, right.SetterVisibility, isGetter: false);

        AddAccessorReason(reasons, "getter", leftGetter, rightGetter);
        AddAccessorReason(reasons, "setter", leftSetter, rightSetter);
        if (leftSetter == ApiVisibility.None || rightSetter == ApiVisibility.None) return;
        var leftInit = EffectiveIsInitOnly(leftType, left);
        var rightInit = EffectiveIsInitOnly(rightType, right);
        if (leftInit == rightInit) return;
        reasons.Add(rightInit
            ? new("setter became init-only; assignments after construction break", Breaking: true)
            : new("init accessor became a setter", Breaking: false));
    }

    private static int EffectiveAccessorVisibility(ApiTypeSurface type, ApiMemberSurface member, int declaredVisibility, bool isGetter)
    {
        if (declaredVisibility > ApiVisibility.None || !member.IsOverride) return declaredVisibility;
        if (type.InheritedMembers?.GetValueOrDefault(member.Identity) is not { } inherited) return declaredVisibility;
        return isGetter ? inherited.GetterVisibility : inherited.SetterVisibility;
    }

    private static bool EffectiveIsInitOnly(ApiTypeSurface type, ApiMemberSurface member)
    {
        if (member.SetterVisibility > ApiVisibility.None || !member.IsOverride) return member.IsInitOnly;
        return type.InheritedMembers?.GetValueOrDefault(member.Identity)?.IsInitOnly ?? member.IsInitOnly;
    }

    private static void AddAccessorReason(List<ApiChangeReason> reasons, string accessor, int left, int right)
    {
        if (left == right) return;
        if (right == ApiVisibility.None)
            reasons.Add(new($"{accessor} removed", Breaking: true));
        else if (left == ApiVisibility.None)
            reasons.Add(new($"{accessor} added", Breaking: false));
        else if (right < left)
            reasons.Add(new($"{accessor} accessibility reduced from {ApiVisibility.Name(left)} to {ApiVisibility.Name(right)}", Breaking: true));
        else
            reasons.Add(new($"{accessor} accessibility increased from {ApiVisibility.Name(left)} to {ApiVisibility.Name(right)}", Breaking: false));
    }

    private static void AddExtensionReasons(List<ApiChangeReason> reasons, ApiMemberSurface left, ApiMemberSurface right)
    {
        if (left.ExtensionKind != right.ExtensionKind)
        {
            if (left.ExtensionKind == ApiExtensionKind.Instance && right.ExtensionKind == ApiExtensionKind.None)
                reasons.Add(new("no longer an extension method; extension-syntax calls break", Breaking: true));
            else if (left.ExtensionKind == ApiExtensionKind.Static && right.ExtensionKind == ApiExtensionKind.None)
                reasons.Add(new("no longer a static extension method; calls via receiver type break", Breaking: true));
            else if (left.ExtensionKind == ApiExtensionKind.None && right.ExtensionKind == ApiExtensionKind.Instance)
                reasons.Add(new("became an extension method", Breaking: false));
            else if (left.ExtensionKind == ApiExtensionKind.None && right.ExtensionKind == ApiExtensionKind.Static)
                reasons.Add(new($"became a static extension method on {right.FormatExtensionReceiverDisplay()}", Breaking: false));
            else
                reasons.Add(new($"extension kind changed from {left.ExtensionKind} to {right.ExtensionKind}", Breaking: true));
        }
        else if (left.ExtensionKind == ApiExtensionKind.Static && left.Kind == "method" && left.ExtensionReceiver != right.ExtensionReceiver)
        {
            reasons.Add(new($"extension receiver changed from {left.FormatExtensionReceiverDisplay()} to {right.FormatExtensionReceiverDisplay()}", Breaking: true));
        }

        if (left.ReceiverModifier != right.ReceiverModifier)
            reasons.Add(new($"extension receiver modifier changed from '{left.ReceiverModifier ?? string.Empty}' to '{right.ReceiverModifier ?? string.Empty}'", Breaking: true));
    }

    private static void AddConstraintReasons(List<ApiChangeReason> reasons, ApiMemberSurface left, ApiMemberSurface right)
    {
        var label = left.Kind == "method" ? "generic constraint" : "extension receiver constraint";
        AddConstraintComparison(
            reasons,
            left.Constraints ?? new Dictionary<string, string>(),
            right.Constraints ?? new Dictionary<string, string>(),
            left.AllowByRefLike ?? new Dictionary<string, string>(),
            right.AllowByRefLike ?? new Dictionary<string, string>(),
            label);
    }

    private static void AddConstraintComparison(
        List<ApiChangeReason> reasons,
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after,
        IReadOnlyDictionary<string, string> beforeAllow,
        IReadOnlyDictionary<string, string> afterAllow,
        string label)
    {
        foreach (var (key, display) in after)
        {
            if (before.ContainsKey(key) || IsConstraintImplied(key, before)) continue;
            reasons.Add(new($"{label} added: {display}", Breaking: true));
        }
        foreach (var (key, display) in before)
        {
            if (after.ContainsKey(key) || IsConstraintImplied(key, after)) continue;
            reasons.Add(new($"{label} removed: {display}", Breaking: false));
        }
        foreach (var (key, display) in beforeAllow)
        {
            if (!afterAllow.ContainsKey(key))
                reasons.Add(new($"{label} removed: {display}; ref struct type arguments are no longer allowed", Breaking: true));
        }
        foreach (var (key, display) in afterAllow)
        {
            if (!beforeAllow.ContainsKey(key))
                reasons.Add(new($"{label} added: {display}", Breaking: false));
        }
    }

    private static bool IsConstraintImplied(string key, IReadOnlyDictionary<string, string> other)
    {
        var colon = key.IndexOf(':');
        if (colon < 0) return false;
        var prefix = key[..(colon + 1)];
        var token = key[(colon + 1)..];
        return token switch
        {
            "new()" => other.ContainsKey(prefix + "struct") || other.ContainsKey(prefix + "unmanaged"),
            "struct" => other.ContainsKey(prefix + "unmanaged"),
            _ => false
        };
    }

    private static void AddParameterReasons(List<ApiChangeReason> reasons, ApiMemberSurface left, ApiMemberSurface right)
    {
        var count = Math.Min(left.Parameters.Count, right.Parameters.Count);
        for (var i = 0; i < count; i++)
        {
            var before = left.Parameters[i];
            var after = right.Parameters[i];
            if (before.Modifier != after.Modifier)
                reasons.Add(new($"parameter {after.Name} modifier changed from '{before.Modifier}' to '{after.Modifier}'", Breaking: true));
            if (before.IsParams != after.IsParams)
                reasons.Add(after.IsParams
                    ? new($"parameter {after.Name} became params", Breaking: false)
                    : new($"parameter {after.Name} is no longer params; callers passing separate arguments break", Breaking: true));
            if (before.Name != after.Name)
                reasons.Add(new($"parameter renamed from {before.Name} to {after.Name}; breaks callers using named arguments", Breaking: false));
            if (before.IsOptional && !after.IsOptional)
                reasons.Add(new($"parameter {after.Name} is no longer optional", Breaking: true));
            else if (!before.IsOptional && after.IsOptional)
                reasons.Add(new($"parameter {after.Name} became optional", Breaking: false));
            else if (before.IsOptional && before.DefaultValue != after.DefaultValue)
                reasons.Add(new($"default value of {after.Name} changed from {before.DefaultValue ?? "(none)"} to {after.DefaultValue ?? "(none)"}; compiled callers keep the old value", Breaking: false));
        }
    }
}
