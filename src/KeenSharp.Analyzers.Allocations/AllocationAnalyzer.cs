using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>Options for <see cref="AllocationAnalyzer"/>.</summary>
public sealed class AllocationAnalyzerOptions
{
    /// <summary>
    /// Assemblies the analyzed assembly references, as files or directories. Needed to tell value types from
    /// reference types declared elsewhere. The analyzed assembly's directory and the running runtime's directory
    /// are always searched.
    /// </summary>
    public IList<string> References { get; } = new List<string>();

    /// <summary>
    /// When true, every method body is checked as if the assembly were marked <c>[assembly: AllocationFree]</c>
    /// (<c>[AllocationFree(false)]</c> still leaves code out), for example to survey code that has no markers yet.
    /// When false (the default), only marked code is checked.
    /// </summary>
    public bool CheckAll { get; set; }
}

/// <summary>The outcome of analyzing one assembly.</summary>
public sealed class AllocationAnalysis
{
    internal AllocationAnalysis(bool isAssemblyMarked, int methodsChecked, int poolCalls, IReadOnlyList<Violation> violations)
    {
        IsAssemblyMarked = isAssemblyMarked;
        MethodsChecked = methodsChecked;
        PoolCalls = poolCalls;
        Violations = violations;
    }

    /// <summary>Whether the assembly carries <c>[assembly: AllocationFree]</c>.</summary>
    public bool IsAssemblyMarked { get; }

    /// <summary>Whether any method body was checked (false when nothing is marked).</summary>
    public bool WasChecked => MethodsChecked > 0;

    /// <summary>The number of method bodies checked: those <c>[AllocationFree]</c> covers.</summary>
    public int MethodsChecked { get; }

    /// <summary>
    /// The calls into recognized allocators and pools in [AllocationFree] code (<c>Pool&lt;T&gt;</c>, <c>Arena</c>,
    /// <c>InstancePool&lt;T&gt;</c>, <c>ArrayPool&lt;T&gt;</c>, KeenSharp.Native, ...): allowed, and counted so they stay visible.
    /// </summary>
    public int PoolCalls { get; }

    /// <summary>Every allocation found, in metadata order.</summary>
    public IReadOnlyList<Violation> Violations { get; }

    /// <summary>Whether any allocation was found.</summary>
    public bool HasViolations => Violations.Count > 0;
}

/// <summary>
/// Checks the IL of the code an assembly marks <c>[AllocationFree]</c>: <c>newobj</c> of reference types (KS001),
/// <c>box</c> (KS002), <c>newarr</c> (KS003), calls to allocating members (KS004) and <see cref="string"/> literals
/// (KS005), each outside throw paths. Allocating through an allocator or pool, managed or native, is fine. Every
/// finding is a warning.
/// </summary>
public static class AllocationAnalyzer
{
    private const int ThrowPathScanLimit = 64;

    /// <summary>Analyzes the assembly at <paramref name="assemblyPath"/>, reading its PDB when one is present.</summary>
    public static AllocationAnalysis Analyze(string assemblyPath, AllocationAnalyzerOptions? options = null)
    {
        options ??= new AllocationAnalyzerOptions();
        using var resolver = CreateResolver(Path.GetDirectoryName(Path.GetFullPath(assemblyPath)), options);
        var parameters = new ReaderParameters
        {
            AssemblyResolver = resolver,
            InMemory = true,
            ReadSymbols = true,
            SymbolReaderProvider = new DefaultSymbolReaderProvider(throwIfNoSymbol: false),
        };
        using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath, parameters);
        return Analyze(assembly, options);
    }

    /// <summary>Analyzes an assembly image, with optional portable PDB symbols.</summary>
    public static AllocationAnalysis Analyze(Stream assembly, Stream? symbols, AllocationAnalyzerOptions? options = null)
    {
        options ??= new AllocationAnalyzerOptions();
        using var resolver = CreateResolver(null, options);
        var parameters = new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = symbols is not null,
            SymbolStream = symbols,
            SymbolReaderProvider = symbols is null ? null : new PortablePdbReaderProvider(),
        };
        using var definition = AssemblyDefinition.ReadAssembly(assembly, parameters);
        return Analyze(definition, options);
    }

    private static AllocationAnalysis Analyze(AssemblyDefinition assembly, AllocationAnalyzerOptions options)
    {
        var isAssemblyMarked = AllocationFreeMarkers.Marker(assembly) == true;
        var assemblyMarker = isAssemblyMarked || options.CheckAll;
        var violations = new List<Violation>();
        var checkedCount = 0;
        var poolCalls = 0;
        foreach (var type in assembly.Modules.SelectMany(m => m.GetTypes()))
        {
            if (AllocationFreeMarkers.IsGeneratedHelperType(type))
            {
                continue;
            }

            foreach (var method in type.Methods)
            {
                if (!method.HasBody
                    || AllocationFreeMarkers.IsLambdaCacheConstructor(method)
                    || AllocationFreeMarkers.IsStateMachineHelper(method)
                    || !AllocationFreeMarkers.IsMarked(method, assemblyMarker))
                {
                    continue;
                }

                checkedCount++;
                poolCalls += new BodyChecker(method, violations).Check();
            }
        }

        return new AllocationAnalysis(isAssemblyMarked, checkedCount, poolCalls, violations);
    }

    private static ReferenceResolver CreateResolver(string? assemblyDirectory, AllocationAnalyzerOptions options)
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
    private sealed class BodyChecker(MethodDefinition method, List<Violation> violations)
    {
        /// <summary>Where memory should come from instead.</summary>
        private const string Backing = "an allocator or pool (KeenSharp's Arena, Pool<T>, InstancePool<T>, NativeArena, ArrayPool<T>)";

        /// <summary>How to leave the code out of the check instead.</summary>
        private const string OptOut = "or leave the member unmarked ([AllocationFree(false)] under a marked type or assembly)";

        private readonly string _member = AllocationFreeMarkers.DisplayName(method);
        private IDictionary<Instruction, SequencePoint>? _sequencePoints;

        /// <summary>Checks the body; returns the number of calls into recognized pools.</summary>
        public int Check()
        {
            var poolCalls = 0;
            foreach (var instruction in method.Body.Instructions)
            {
                switch (instruction.OpCode.Code)
                {
                    case Code.Newobj:
                        CheckNewObject(instruction, (MethodReference)instruction.Operand);
                        break;
                    case Code.Newarr:
                        Report(Rules.KS003_NewArray, instruction,
                            $"'{_member}' allocates an array 'new {Display((TypeReference)instruction.Operand)}[]'. Use stackalloc, an [InlineArray] struct, an owned array, or {Backing}, {OptOut}.");
                        break;
                    case Code.Box:
                        CheckBox(instruction, (TypeReference)instruction.Operand);
                        break;
                    case Code.Call:
                    case Code.Callvirt:
                        var callee = (MethodReference)instruction.Operand;
                        if (RecognizedPools.Default.IsPoolMember(callee, TryResolve))
                        {
                            poolCalls++;
                        }

                        CheckCall(instruction, callee);
                        break;
                    case Code.Ldstr:
                        CheckStringLiteral(instruction);
                        break;
                }
            }

            return poolCalls;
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
                message = $"'{_member}' allocates an iterator or async state machine. Write a struct enumerator instead, {OptOut}.";
            }
            else
            {
                message = $"'{_member}' allocates '{Display(type)}' with new. Use a struct or {Backing}, {OptOut}.";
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
                $"'{_member}' calls '{Display(callee.DeclaringType)}.{callee.Name}', which allocates.{hint} Or leave the member unmarked.");
        }

        /// <summary>A string literal is fine on the way to a throw, or into a Throw* helper that never returns.</summary>
        private void CheckStringLiteral(Instruction instruction)
        {
            if (!LeadsToThrow(instruction))
            {
                Report(Rules.KS005_StringLiteral, instruction,
                    $"'{_member}' uses the string literal \"{Truncate((string)instruction.Operand)}\". Keep System.String at the boundary: use a UTF-8 literal (\"...\"u8), {OptOut}.");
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
