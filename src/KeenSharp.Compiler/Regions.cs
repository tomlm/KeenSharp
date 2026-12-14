using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace KeenSharp.Compiler;

/// <summary>What a <c>.ks</c> method does with an arena-object (or delegate) parameter, for Patina's region rules (PAT032).</summary>
internal enum ParameterRegion
{
    /// <summary>Used, passed on to borrows, or returned, but never kept: <c>[Borrowed]</c>.</summary>
    Borrowed,

    /// <summary>Kept only in the receiver (<c>this.f = p</c>), or in an object from another parameter's region: <c>[StoredIn]</c>.</summary>
    StoredIn,

    /// <summary>Kept somewhere else, or something Keen# can't follow: no attribute, so arena objects can't be passed to it.</summary>
    Escapes,
}

/// <summary>A parameter's inferred fact; <see cref="Target"/> is the parameter a <see cref="ParameterRegion.StoredIn"/> names (null: the receiver).</summary>
internal readonly record struct ParameterFact(ParameterRegion Kind, string? Target = null);

/// <summary>
/// Infers Patina's <c>[Borrowed]</c> and <c>[StoredIn]</c> for the parameters of <c>.ks</c> methods and constructors whose
/// type is an arena class or a delegate (design.md, "Arena objects and their regions"). Patina owns the rule and
/// checks the lowered code against these attributes (PAT032); Keen# only writes them, so users never do.
/// </summary>
/// <remarks>
/// A parameter is <see cref="ParameterRegion.Borrowed"/> when every use of it (and of locals assigned from it) is a member
/// access, a call on it, a comparison, a return, or an argument to a parameter that borrows: a <c>.ks</c> parameter
/// inferred <c>[Borrowed]</c>, one declared <c>[Borrowed]</c>, or a delegate parameter of <c>Parallel.For</c>,
/// <c>Parallel.ForEach</c>, <c>Parallel.Invoke</c>, <c>List&lt;T&gt;.ForEach</c> or <c>Array.ForEach</c> (which Patina's
/// built-in manifest marks the same way). A lambda that uses it must itself go to such a parameter. Stored in a field of
/// <c>this</c>, or in an object from another parameter's region, it is <see cref="ParameterRegion.StoredIn"/>. Anything
/// else escapes. Calls between <c>.ks</c> methods are solved to a fixed point, starting from "borrowed".
/// </remarks>
internal sealed class RegionInference
{
    private readonly OwnershipFacts _facts;
    private readonly Compilation _compilation;
    private readonly Dictionary<IParameterSymbol, ParameterFact> _results = new(SymbolEqualityComparer.Default);
    private readonly List<(IMethodSymbol Method, IOperation Body, IParameterSymbol Parameter)> _candidates = [];

    public RegionInference(IEnumerable<SyntaxTree> keenTrees, Compilation compilation, OwnershipFacts facts)
    {
        _facts = facts;
        _compilation = compilation;
        foreach (var tree in keenTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(declaration) is not IMethodSymbol method
                    || method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor)
                    || model.GetOperation(declaration) is not { } body)
                {
                    continue;
                }

                foreach (var parameter in method.Parameters)
                {
                    if (IsCandidate(parameter))
                    {
                        _candidates.Add((method, body, parameter));
                        _results[parameter] = new ParameterFact(ParameterRegion.Borrowed);
                    }
                }
            }
        }

        // Greatest fixed point: start from "borrowed" and only ever weaken.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (method, body, parameter) in _candidates)
            {
                var fact = Classify(method, body, parameter);
                if (fact != _results[parameter])
                {
                    _results[parameter] = fact;
                    changed = true;
                }
            }
        }
    }

    /// <summary>The inferred fact, or null for a parameter Keen# doesn't annotate.</summary>
    public ParameterFact? FactFor(IParameterSymbol parameter)
        => _results.TryGetValue(parameter.OriginalDefinition, out var fact) ? fact : null;

    /// <summary>A by-value parameter that could receive an arena object (an arena class) or a lambda capturing one (a delegate).</summary>
    private bool IsCandidate(IParameterSymbol parameter)
        => parameter.RefKind == RefKind.None
            && !parameter.GetAttributes().Any(a => a.AttributeClass?.Name is "BorrowedAttribute" or "StoredInAttribute" or "OwnsAttribute")
            && (_facts.IsArenaClass(parameter.Type) || parameter.Type.TypeKind == TypeKind.Delegate);

    private ParameterFact Classify(IMethodSymbol method, IOperation body, IParameterSymbol parameter)
    {
        var aliases = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { parameter };
        string? target = null;
        var stored = false;
        var pending = new Queue<ISymbol>();
        pending.Enqueue(parameter);
        var done = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        while (pending.Count > 0)
        {
            var symbol = pending.Dequeue();
            if (!done.Add(symbol))
            {
                continue;
            }

            foreach (var reference in Descendants(body))
            {
                var referenced = reference switch
                {
                    IParameterReferenceOperation p => (ISymbol)p.Parameter,
                    ILocalReferenceOperation l => l.Local,
                    _ => null,
                };
                if (referenced is null || !SymbolEqualityComparer.Default.Equals(referenced, symbol))
                {
                    continue;
                }

                // Writes to the alias itself are not uses of the parameter's value.
                if (reference.Parent is ISimpleAssignmentOperation { Target: var written } && written == reference)
                {
                    continue;
                }

                if (!InNonEscapingLambdas(reference, body))
                {
                    return new ParameterFact(ParameterRegion.Escapes);
                }

                switch (Use(method, reference, out var alias, out var storedIn))
                {
                    case ParameterRegion.Escapes:
                        return new ParameterFact(ParameterRegion.Escapes);

                    case ParameterRegion.StoredIn:
                        if (stored && storedIn != target)
                        {
                            return new ParameterFact(ParameterRegion.Escapes);
                        }

                        stored = true;
                        target = storedIn;
                        break;
                }

                if (alias is not null && aliases.Add(alias))
                {
                    pending.Enqueue(alias);
                }
            }
        }

        return stored ? new ParameterFact(ParameterRegion.StoredIn, target) : new ParameterFact(ParameterRegion.Borrowed);
    }

    /// <summary>How one reference uses the value: a borrow, a store into the receiver or another parameter's object, an alias, or an escape.</summary>
    private ParameterRegion Use(IMethodSymbol method, IOperation reference, out ISymbol? alias, out string? storedIn)
    {
        alias = null;
        storedIn = null;
        var value = reference;
        while (true)
        {
            var consumer = Consumer(value, out var child);
            switch (consumer)
            {
                case null:
                case IExpressionStatementOperation:
                case IReturnOperation:
                case IIsPatternOperation:
                case IIsTypeOperation:
                case IBinaryOperation:
                case IUnaryOperation:
                case IInterpolationOperation:
                case IFieldReferenceOperation { Instance: var instance } when instance == child:
                case IPropertyReferenceOperation { Instance: var propertyInstance } when propertyInstance == child:
                case IInvocationOperation { Instance: var receiver } when receiver == child:
                case IConditionalAccessOperation { Operation: var accessed } when accessed == child:
                    return ParameterRegion.Borrowed;

                case IConditionalOperation conditional when conditional.WhenTrue == child || conditional.WhenFalse == child:
                case ICoalesceOperation:
                    value = consumer;
                    continue;

                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                    alias = declarator.Symbol;
                    return ParameterRegion.Borrowed;

                case ISimpleAssignmentOperation assignment when assignment.Value == child:
                    return Store(method, assignment.Target, out alias, out storedIn);

                case IArgumentOperation { Parameter: { } parameter } argument:
                    if (argument.Parent is IInvocationOperation marker && IsPassThrough(marker.TargetMethod))
                    {
                        value = marker;
                        continue;
                    }

                    return Argument(method, argument, parameter, out storedIn);

                default:
                    return ParameterRegion.Escapes;
            }
        }
    }

    /// <summary>A store of the value into <paramref name="target"/>.</summary>
    private static ParameterRegion Store(IMethodSymbol method, IOperation target, out ISymbol? alias, out string? storedIn)
    {
        alias = null;
        storedIn = null;
        switch (Unwrap(target))
        {
            case ILocalReferenceOperation local:
                alias = local.Local;
                return ParameterRegion.Borrowed;

            case IMemberReferenceOperation { Member.IsStatic: false, Instance: { } instance } member when member is IFieldReferenceOperation or IPropertyReferenceOperation:
                switch (Unwrap(instance))
                {
                    case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when !method.IsStatic:
                        return ParameterRegion.StoredIn;
                    case IParameterReferenceOperation { Parameter: var holder } when holder.ContainingSymbol.Equals(method, SymbolEqualityComparer.Default) && holder.RefKind == RefKind.None:
                        storedIn = holder.Name;
                        return ParameterRegion.StoredIn;
                    default:
                        return ParameterRegion.Escapes;
                }

            default:
                return ParameterRegion.Escapes;
        }
    }

    /// <summary>The value passed as an argument.</summary>
    private ParameterRegion Argument(IMethodSymbol method, IArgumentOperation argument, IParameterSymbol parameter, out string? storedIn)
    {
        storedIn = null;
        if (parameter.RefKind != RefKind.None)
        {
            return ParameterRegion.Escapes;
        }

        var callee = parameter.OriginalDefinition;
        var fact = Declared(callee) ?? FactFor(callee);
        if (fact is null || fact.Value.Kind == ParameterRegion.Escapes)
        {
            return IsBclBorrow(callee) ? ParameterRegion.Borrowed : ParameterRegion.Escapes;
        }

        if (fact.Value.Kind == ParameterRegion.Borrowed)
        {
            return ParameterRegion.Borrowed;
        }

        // [StoredIn]: kept by the callee's receiver (a constructor: the new object), or by another of its arguments.
        switch (argument.Parent)
        {
            case IInvocationOperation invocation when fact.Value.Target is null:
                // this.Link(p), or : this(p) from a constructor: kept by this object; other.Link(p): by another parameter's.
                switch (invocation.Instance is { } receiver ? Unwrap(receiver) : null)
                {
                    case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when !method.IsStatic:
                        return ParameterRegion.StoredIn;
                    case IParameterReferenceOperation { Parameter: var keeper } when keeper.ContainingSymbol.Equals(method, SymbolEqualityComparer.Default) && keeper.RefKind == RefKind.None:
                        storedIn = keeper.Name;
                        return ParameterRegion.StoredIn;
                    default:
                        return ParameterRegion.Escapes;
                }

            case IObjectCreationOperation creation when fact.Value.Target is null:
                return CreationRegion(method, creation, out storedIn);

            case IInvocationOperation invocation:
                var holder = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == fact.Value.Target)?.Value;
                switch (holder is null ? null : Unwrap(holder))
                {
                    case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when !method.IsStatic:
                        return ParameterRegion.StoredIn;
                    case IParameterReferenceOperation { Parameter: var other } when other.ContainingSymbol.Equals(method, SymbolEqualityComparer.Default) && other.RefKind == RefKind.None:
                        storedIn = other.Name;
                        return ParameterRegion.StoredIn;
                    default:
                        return ParameterRegion.Escapes;
                }

            default:
                return ParameterRegion.Escapes;
        }
    }

    /// <summary>
    /// <c>new(x) C(p)</c> where C keeps <c>p</c>: the new object's region is the allocator's, which the <c>x</c> names.
    /// From an arena local of this method (an inner region), keeping a parameter is fine; from an arena parameter, the
    /// parameter must outlive the caller's arena (<c>[StoredIn(nameof(x))]</c>); from an arena field of <c>this</c>, the
    /// instance (<c>[StoredIn]</c>); from the heap or a pool (a heap object), it escapes.
    /// </summary>
    private ParameterRegion CreationRegion(IMethodSymbol method, IObjectCreationOperation creation, out string? storedIn)
    {
        storedIn = null;
        if (!_facts.IsArenaClass(creation.Type)
            || creation.Initializer is not null
            || creation.Syntax is not BaseObjectCreationExpressionSyntax syntax
            || Allocators.NewObjectInMarker(syntax) is not { } marker)
        {
            return ParameterRegion.Escapes;
        }

        var model = _compilation.GetSemanticModel(syntax.SyntaxTree);
        var allocator = OwnershipFacts.Strip(Allocators.AllocatorOf(marker));
        var symbol = model.GetSymbolInfo(allocator).Symbol;
        switch (symbol)
        {
            case ILocalSymbol:
                return ParameterRegion.Borrowed;
            case IParameterSymbol parameter when SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, method):
                storedIn = parameter.Name;
                return ParameterRegion.StoredIn;
            case IFieldSymbol { IsStatic: false } when !method.IsStatic
                && allocator is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }:
                return ParameterRegion.StoredIn;
            default:
                return ParameterRegion.Escapes;
        }
    }

    /// <summary>A parameter's declared Patina fact, from its attributes.</summary>
    private static ParameterFact? Declared(IParameterSymbol parameter)
    {
        foreach (var attribute in parameter.GetAttributes())
        {
            switch (attribute.AttributeClass?.Name)
            {
                case "BorrowedAttribute":
                    return new ParameterFact(ParameterRegion.Borrowed);
                case "StoredInAttribute":
                    return new ParameterFact(ParameterRegion.StoredIn, attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null);
            }
        }

        return null;
    }

    /// <summary>
    /// The BCL delegate parameters that only run during the call, as Patina's built-in manifest marks them
    /// (<c>borrowed=</c> entries in bcl.patina.txt): Keen# needs the same facts to infer its own parameters.
    /// </summary>
    private static bool IsBclBorrow(IParameterSymbol parameter)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol { ContainingType: { } type } method)
        {
            return false;
        }

        var ns = type.ContainingNamespace?.ToDisplayString();
        return (ns, type.Name, method.Name, parameter.Name) switch
        {
            ("System.Threading.Tasks", "Parallel", "For" or "ForEach", "body" or "localInit" or "localFinally") => true,
            ("System.Threading.Tasks", "Parallel", "Invoke", "actions") => true,
            ("System.Collections.Generic", "List", "ForEach", "action") => true,
            ("System", "Array", "ForEach", "action") => true,
            _ => false,
        };
    }

    /// <summary><c>move</c>/<c>take</c> markers and Patina's <c>Own</c> helpers hand the value on unchanged.</summary>
    private static bool IsPassThrough(IMethodSymbol method)
        => method.ContainingType?.Name is "__KeenMarkers" && method.Name is "Move" or "Take"
            || method.ContainingType is { Name: "Own", ContainingNamespace.Name: "Patina" };

    /// <summary>
    /// Whether every lambda between <paramref name="reference"/> and the method body goes straight to a parameter that
    /// borrows (so it runs only during that call).
    /// </summary>
    private bool InNonEscapingLambdas(IOperation reference, IOperation body)
    {
        for (var current = reference.Parent; current is not null && current != body; current = current.Parent)
        {
            if (current is ILocalFunctionOperation)
            {
                return false;
            }

            if (current is not IAnonymousFunctionOperation lambda)
            {
                continue;
            }

            var consumer = Consumer(lambda.Parent is IDelegateCreationOperation creation ? creation : lambda, out _);
            if (consumer is not IArgumentOperation { Parameter: { } parameter }
                || !((Declared(parameter.OriginalDefinition) ?? FactFor(parameter.OriginalDefinition))?.Kind == ParameterRegion.Borrowed || IsBclBorrow(parameter.OriginalDefinition)))
            {
                return false;
            }
        }

        return true;
    }

    private static IOperation? Consumer(IOperation operation, out IOperation child)
    {
        child = operation;
        var parent = operation.Parent;
        while (parent is IParenthesizedOperation or IConversionOperation { Conversion.IsUserDefined: false } or IDelegateCreationOperation)
        {
            child = parent;
            parent = parent.Parent;
        }

        return parent;
    }

    private static IOperation Unwrap(IOperation operation)
    {
        while (operation is IParenthesizedOperation or IConversionOperation { Conversion.IsUserDefined: false })
        {
            operation = operation is IParenthesizedOperation p ? p.Operand : ((IConversionOperation)operation).Operand;
        }

        return operation;
    }

    private static IEnumerable<IOperation> Descendants(IOperation root)
    {
        var stack = new Stack<IOperation>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            foreach (var child in current.ChildOperations)
            {
                stack.Push(child);
            }
        }
    }
}
