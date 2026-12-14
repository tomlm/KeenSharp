using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>The allocation guarantee an assembly declares, and the verifier checks.</summary>
public enum VerificationLevel
{
    /// <summary>No level: the assembly was not checked.</summary>
    None,

    /// <summary>
    /// <c>[assembly: PooledGC]</c>, the default target: no new GC allocations in steady state outside
    /// <c>[AllowGC]</c>. Calls into recognized managed pools are allowed.
    /// </summary>
    PooledGC,

    /// <summary>
    /// <c>[assembly: NoGC]</c>, the strict opt-in: no GC allocations at all outside <c>[AllowGC]</c>. Managed pools are
    /// rejected too (KS006); memory comes from native backings.
    /// </summary>
    NoGC,
}

/// <summary>Options for <see cref="AllocationVerifier"/>.</summary>
public sealed class VerifierOptions
{
    /// <summary>
    /// Assemblies the verified assembly references, as files or directories. Needed to tell value types from
    /// reference types declared elsewhere. The verified assembly's directory and the running runtime's directory
    /// are always searched.
    /// </summary>
    public IList<string> References { get; } = new List<string>();

    /// <summary>
    /// When true (the default), an assembly with neither <c>[assembly: PooledGC]</c> nor <c>[assembly: NoGC]</c> is not
    /// checked. Set false to check such an assembly at the <see cref="VerificationLevel.PooledGC"/> level, for example
    /// hand-written C# that is a candidate for a marker.
    /// </summary>
    public bool RequireLevelMarker { get; set; } = true;

    /// <summary>
    /// The level the build expects (from <c>&lt;KeenSharpVerifyLevel&gt;</c>), or null to take whatever the assembly
    /// declares. When set, an assembly that declares a different level, or none, fails with KS000.
    /// </summary>
    public VerificationLevel? ExpectedLevel { get; set; }
}

/// <summary>The outcome of verifying one assembly.</summary>
public sealed class VerificationResult
{
    internal VerificationResult(
        VerificationLevel declaredLevel,
        VerificationLevel level,
        int methodsChecked,
        IReadOnlyList<Violation> violations,
        IReadOnlyList<string> allowGCSites)
    {
        DeclaredLevel = declaredLevel;
        Level = level;
        MethodsChecked = methodsChecked;
        Violations = violations;
        AllowGCSites = allowGCSites;
    }

    /// <summary>
    /// The level the assembly's attribute declares: <see cref="VerificationLevel.None"/> for neither attribute (or for
    /// both, which is reported as KS000).
    /// </summary>
    public VerificationLevel DeclaredLevel { get; }

    /// <summary>The level method bodies were checked at; <see cref="VerificationLevel.None"/> when they weren't.</summary>
    public VerificationLevel Level { get; }

    /// <summary>Whether the assembly declares <c>[assembly: NoGC]</c>.</summary>
    public bool IsNoGC => DeclaredLevel == VerificationLevel.NoGC;

    /// <summary>Whether the assembly declares <c>[assembly: PooledGC]</c>.</summary>
    public bool IsPooledGC => DeclaredLevel == VerificationLevel.PooledGC;

    /// <summary>Whether method bodies were checked (false for an unmarked assembly when a marker is required).</summary>
    public bool WasChecked => Level != VerificationLevel.None;

    /// <summary>The number of method bodies checked, not counting <c>[AllowGC]</c> ones.</summary>
    public int MethodsChecked { get; }

    /// <summary>Every violation, in metadata order.</summary>
    public IReadOnlyList<Violation> Violations { get; }

    /// <summary>The <c>[AllowGC]</c> members and types, so allocation stays visible and countable.</summary>
    public IReadOnlyList<string> AllowGCSites { get; }

    /// <summary>Whether any violation is an error.</summary>
    public bool HasErrors => Violations.Any(v => v.Rule.Severity == Severity.Error);
}

/// <summary>
/// Checks the IL of an assembly against its declared allocation level: <c>newobj</c> of reference types, <c>box</c>,
/// <c>newarr</c>, calls to allocating members and <see cref="string"/> literals outside throw paths at both levels, and
/// calls into managed pools at the <see cref="VerificationLevel.NoGC"/> level.
/// </summary>
public static class AllocationVerifier
{
    private const string NoGCAttributeName = "KeenSharp.NoGCAttribute";
    private const string PooledGCAttributeName = "KeenSharp.PooledGCAttribute";
    private const int ThrowPathScanLimit = 64;

    /// <summary>Verifies the assembly at <paramref name="assemblyPath"/>, reading its PDB when one is present.</summary>
    public static VerificationResult Verify(string assemblyPath, VerifierOptions? options = null)
    {
        options ??= new VerifierOptions();
        using var resolver = CreateResolver(Path.GetDirectoryName(Path.GetFullPath(assemblyPath)), options);
        var parameters = new ReaderParameters
        {
            AssemblyResolver = resolver,
            InMemory = true,
            ReadSymbols = true,
            SymbolReaderProvider = new DefaultSymbolReaderProvider(throwIfNoSymbol: false),
        };
        using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath, parameters);
        return Verify(assembly, options);
    }

    /// <summary>Verifies an assembly image, with optional portable PDB symbols.</summary>
    public static VerificationResult Verify(Stream assembly, Stream? symbols, VerifierOptions? options = null)
    {
        options ??= new VerifierOptions();
        using var resolver = CreateResolver(null, options);
        var parameters = new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = symbols is not null,
            SymbolStream = symbols,
            SymbolReaderProvider = symbols is null ? null : new PortablePdbReaderProvider(),
        };
        using var definition = AssemblyDefinition.ReadAssembly(assembly, parameters);
        return Verify(definition, options);
    }

    private static VerificationResult Verify(AssemblyDefinition assembly, VerifierOptions options)
    {
        var isNoGC = assembly.CustomAttributes.Any(a => a.AttributeType.FullName == NoGCAttributeName);
        var isPooledGC = assembly.CustomAttributes.Any(a => a.AttributeType.FullName == PooledGCAttributeName);
        var sites = assembly.Modules.SelectMany(GcAllowance.Sites).ToList();
        if (isNoGC && isPooledGC)
        {
            return Invalid(VerificationLevel.None, sites,
                $"'{assembly.Name.Name}' carries both [assembly: PooledGC] and [assembly: NoGC]. Keep one: PooledGC allows managed pools, NoGC allows no GC allocations at all.");
        }

        var declared = isNoGC ? VerificationLevel.NoGC : isPooledGC ? VerificationLevel.PooledGC : VerificationLevel.None;
        if (options.ExpectedLevel is { } expected && expected != VerificationLevel.None && expected != declared)
        {
            var found = declared == VerificationLevel.None ? "neither [assembly: PooledGC] nor [assembly: NoGC]" : $"[assembly: {declared}]";
            return Invalid(declared, sites,
                $"The build expects '{assembly.Name.Name}' at the {expected} level (KeenSharpVerifyLevel), but the assembly declares {found}. Add [assembly: {expected}], or change KeenSharpVerifyLevel to match.");
        }

        var level = declared;
        if (level == VerificationLevel.None)
        {
            if (options.RequireLevelMarker)
            {
                return new VerificationResult(declared, VerificationLevel.None, 0, [], sites);
            }

            level = VerificationLevel.PooledGC;
        }

        var violations = new List<Violation>();
        var checkedCount = 0;
        foreach (var type in assembly.Modules.SelectMany(m => m.GetTypes()))
        {
            if (GcAllowance.IsGeneratedHelperType(type))
            {
                continue;
            }

            foreach (var method in type.Methods)
            {
                if (!method.HasBody
                    || GcAllowance.IsLambdaCacheConstructor(method)
                    || GcAllowance.IsStateMachineHelper(method)
                    || GcAllowance.IsAllowed(method))
                {
                    continue;
                }

                checkedCount++;
                new BodyChecker(method, level, violations).Check();
            }
        }

        return new VerificationResult(declared, level, checkedCount, violations, sites);
    }

    private static VerificationResult Invalid(VerificationLevel declared, IReadOnlyList<string> sites, string message)
        => new(declared, VerificationLevel.None, 0, [new Violation(Rules.KS000_InvalidLevel, string.Empty, message, null, 0, 0, 0)], sites);

    private static ReferenceResolver CreateResolver(string? assemblyDirectory, VerifierOptions options)
    {
        var resolver = new ReferenceResolver();
        foreach (var directory in resolver.GetSearchDirectories())
        {
            resolver.RemoveSearchDirectory(directory);
        }

        if (assemblyDirectory is not null)
        {
            resolver.AddSearchDirectory(assemblyDirectory);
        }

        foreach (var reference in options.References)
        {
            if (Directory.Exists(reference))
            {
                resolver.AddSearchDirectory(reference);
            }
            else if (File.Exists(reference))
            {
                resolver.AddFile(reference);
            }
        }

        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeDirectory))
        {
            resolver.AddSearchDirectory(runtimeDirectory);
        }

        return resolver;
    }

    /// <summary>Resolves references from exact files first (the compiler's reference list), then directories.</summary>
    private sealed class ReferenceResolver : DefaultAssemblyResolver
    {
        private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

        public void AddFile(string path) => _files.TryAdd(Path.GetFileNameWithoutExtension(path), path);

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (_files.TryGetValue(name.Name, out var path))
            {
                var definition = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this, InMemory = true });
                RegisterAssembly(definition);
                _files.Remove(name.Name);
                return definition;
            }

            return base.Resolve(name, parameters);
        }
    }

    /// <summary>Walks one method body and records its violations.</summary>
    private sealed class BodyChecker(MethodDefinition method, VerificationLevel level, List<Violation> violations)
    {
        private readonly string _member = GcAllowance.DisplayName(method);

        /// <summary>Where memory should come from instead, at this level.</summary>
        private string Backing => level == VerificationLevel.NoGC
            ? "native memory (KeenSharp.Native)"
            : "a pool (KeenSharp.Pool<T>, ArrayPool<T>)";
        private IDictionary<Instruction, SequencePoint>? _sequencePoints;

        public void Check()
        {
            // Depth of nested gc { } regions: the IL between Gc.Begin() and Gc.End() may allocate.
            var gcDepth = 0;
            foreach (var instruction in method.Body.Instructions)
            {
                switch (GcAllowance.GcRegionMarker(instruction))
                {
                    case 1:
                        gcDepth++;
                        continue;
                    case -1:
                        gcDepth = Math.Max(0, gcDepth - 1);
                        continue;
                }

                if (gcDepth > 0)
                {
                    continue;
                }

                switch (instruction.OpCode.Code)
                {
                    case Code.Newobj:
                        if (!CheckManagedPool(instruction, (MethodReference)instruction.Operand))
                        {
                            CheckNewObject(instruction, (MethodReference)instruction.Operand);
                        }

                        break;
                    case Code.Newarr:
                        Report(Rules.KS003_NewArray, instruction,
                            $"'{_member}' allocates an array 'new {Display((TypeReference)instruction.Operand)}[]'. Use stackalloc, an [InlineArray] struct, or {Backing}, or mark the member [AllowGC].");
                        break;
                    case Code.Box:
                        CheckBox(instruction, (TypeReference)instruction.Operand);
                        break;
                    case Code.Call:
                    case Code.Callvirt:
                        if (!CheckManagedPool(instruction, (MethodReference)instruction.Operand))
                        {
                            CheckCall(instruction, (MethodReference)instruction.Operand);
                        }

                        break;
                    case Code.Ldstr:
                        CheckStringLiteral(instruction);
                        break;
                }
            }
        }

        private void CheckNewObject(Instruction instruction, MethodReference constructor)
        {
            var type = constructor.DeclaringType;
            if (IsValueType(type) == true)
            {
                return;
            }

            // Exceptions are reserved for panics: allocating one on the way to 'throw' is allowed.
            if (instruction.Next?.OpCode.Code == Code.Throw && DerivesFrom(type, "System.Exception"))
            {
                return;
            }

            var name = type.GetElementType().Name;
            string message;
            if (DerivesFrom(type, "System.MulticastDelegate"))
            {
                message = $"'{_member}' creates a delegate '{Display(type)}'. Pass a struct that implements an interface, as a constrained generic, instead.";
            }
            else if (name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal))
            {
                message = $"'{_member}' captures local variables in a closure, which allocates. Pass the state explicitly, or use a struct that implements an interface.";
            }
            else if (name.Contains(">d__", StringComparison.Ordinal))
            {
                message = $"'{_member}' allocates an iterator or async state machine. Write a struct enumerator instead, or mark the member [AllowGC].";
            }
            else
            {
                message = $"'{_member}' allocates '{Display(type)}' with new. Use a struct or {Backing}, or mark the member [AllowGC].";
            }

            Report(Rules.KS001_NewReferenceType, instruction, message);
        }

        private void CheckBox(Instruction instruction, TypeReference type)
        {
            var next = instruction.Next?.OpCode.Code;

            // 'box T' straight into a null or type test is folded away by the JIT (generic 'x == null', 'x is I').
            var isTest = next is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S or Code.Isinst
                || (next is Code.Ldnull
                    && instruction.Next!.Next?.OpCode.Code is Code.Ceq or Code.Cgt_Un or Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S);
            if (type.ContainsGenericParameter)
            {
                if (!isTest)
                {
                    Report(Rules.KS002_Box, instruction,
                        $"'{_member}' boxes type parameter '{Display(type)}', which allocates when it is a value type. Use a constrained call, or constrain the type parameter.");
                }

                return;
            }

            // Boxing a reference type is a no-op.
            if (IsValueType(type) == false || (isTest && next is not Code.Isinst))
            {
                return;
            }

            Report(Rules.KS002_Box, instruction,
                $"'{_member}' boxes '{Display(type)}' to object or an interface. Use a generic method constrained to the interface instead.");
        }

        /// <summary>
        /// At the NoGC level, reports a call into (or construction of) a recognized managed pool and returns true. At the
        /// PooledGC level those calls are allowed, and the other checks still see them (KS004 for a pool member that
        /// allocates per call, KS001 for creating a pool that is a class).
        /// </summary>
        private bool CheckManagedPool(Instruction instruction, MethodReference callee)
        {
            if (level != VerificationLevel.NoGC || !RecognizedPools.Default.IsPoolMember(callee, TryResolve))
            {
                return false;
            }

            var member = callee.Name == ".ctor" ? "new " + Display(callee.DeclaringType) : Display(callee.DeclaringType) + "." + callee.Name;
            Report(Rules.KS006_ManagedPoolInNoGC, instruction,
                $"'{_member}' uses the managed pool member '{member}' in a NoGC assembly; its memory lives on the GC heap. Use a native backing (KeenSharp.Native's NativePool<T> or NativeArena), lower the assembly to [assembly: PooledGC], or mark the member [AllowGC].");
            return true;
        }

        private void CheckCall(Instruction instruction, MethodReference callee)
        {
            if (!AllocatingMembers.Default.Allocates(callee, IsValueType))
            {
                return;
            }

            var hint = callee.DeclaringType.FullName == "System.String" || callee.Name == "ToString"
                ? " Format into a Span<char> or an owned UTF-8 string instead."
                : callee.Name is "Rent" or "Allocate"
                    ? " It allocates an owner object on every call; rent arrays from ArrayPool<T>, or leases from KeenSharp.Pool<T>, instead."
                    : string.Empty;
            Report(Rules.KS004_AllocatingCall, instruction,
                $"'{_member}' calls '{Display(callee.DeclaringType)}.{callee.Name}', which allocates.{hint} Or mark the member [AllowGC].");
        }

        /// <summary>A string literal is fine on the way to a throw, or into a Throw* helper that never returns.</summary>
        private void CheckStringLiteral(Instruction instruction)
        {
            if (!LeadsToThrow(instruction))
            {
                Report(Rules.KS005_StringLiteral, instruction,
                    $"'{_member}' uses the string literal \"{Truncate((string)instruction.Operand)}\". Keep System.String at the boundary: use a UTF-8 literal (\"...\"u8) or mark the member [AllowGC].");
            }
        }

        /// <summary>Whether straight-line code after <paramref name="instruction"/> reaches a throw before any branch or return.</summary>
        private static bool LeadsToThrow(Instruction instruction)
        {
            var next = instruction.Next;
            for (var scanned = 0; next is not null && scanned < ThrowPathScanLimit; scanned++, next = next.Next)
            {
                switch (next.OpCode.FlowControl)
                {
                    case FlowControl.Throw:
                        return true;
                    case FlowControl.Call when next.Operand is MethodReference callee && IsThrowHelper(callee):
                        return true;
                    case FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return:
                        return false;
                }
            }

            return false;
        }

        private static bool IsThrowHelper(MethodReference callee)
        {
            if (callee.Name.StartsWith("Throw", StringComparison.Ordinal))
            {
                return true;
            }

            var definition = TryResolve(callee);
            return definition is not null
                && definition.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute");
        }

        private void Report(Rule rule, Instruction instruction, string message)
        {
            var (file, line, column) = Locate(instruction);
            violations.Add(new Violation(rule, _member, message, file, line, column, instruction.Offset));
        }

        private (string? File, int Line, int Column) Locate(Instruction instruction)
        {
            if (!method.DebugInformation.HasSequencePoints)
            {
                return (null, 0, 0);
            }

            _sequencePoints ??= method.DebugInformation.GetSequencePointMapping();
            for (var current = instruction; current is not null; current = current.Previous)
            {
                if (_sequencePoints.TryGetValue(current, out var point) && !point.IsHidden)
                {
                    return (point.Document.Url, point.StartLine, point.StartColumn);
                }
            }

            return (null, 0, 0);
        }

        private static string Truncate(string text) => text.Length <= 40 ? text : text[..37] + "...";
    }

    /// <summary>True or false when known; null for an unresolved type parameter.</summary>
    internal static bool? IsValueType(TypeReference type)
    {
        switch (type)
        {
            case GenericParameter:
                return null;
            case ArrayType:
                return false;
            case PointerType or ByReferenceType or FunctionPointerType:
                return true;
            case GenericInstanceType instance:
                return IsValueType(instance.ElementType);
            case RequiredModifierType required:
                return IsValueType(required.ElementType);
            case OptionalModifierType optional:
                return IsValueType(optional.ElementType);
        }

        return TryResolve(type)?.IsValueType ?? type.IsValueType;
    }

    private static bool DerivesFrom(TypeReference type, string baseFullName)
    {
        for (var current = TryResolve(type); current is not null; current = current.BaseType is null ? null : TryResolve(current.BaseType))
        {
            if (current.FullName == baseFullName)
            {
                return true;
            }
        }

        return false;
    }

    private static TypeDefinition? TryResolve(TypeReference type)
    {
        try
        {
            return type.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }

    private static MethodDefinition? TryResolve(MethodReference method)
    {
        try
        {
            return method.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }

    private static string Display(TypeReference type)
    {
        var element = type.GetElementType();
        var name = element.FullName.Replace('/', '.');
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        if (tick >= 0)
        {
            name = name[..tick];
        }

        if (type is GenericInstanceType instance)
        {
            name += "<" + string.Join(", ", instance.GenericArguments.Select(Display)) + ">";
        }

        return name.StartsWith("System.", StringComparison.Ordinal) && name.IndexOf('.', 7) < 0 ? name[7..] : name;
    }
}
