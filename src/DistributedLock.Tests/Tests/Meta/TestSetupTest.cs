#if NETCOREAPP // no need to run this on multiple frameworks
using NUnit.Framework;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Medallion.Threading.Tests.Meta;

[Category("CI")]
public class TestSetupTest
{
    private static string TestRootNamespace => typeof(TestHelper).Namespace!;

    [Test]
    public void VerifyAllTestsAreCreated()
    {
        var testCaseClasses = this.GetType().Assembly
            .GetTypes()
            .Where(
                t => t.IsAbstract 
                    && t.IsClass 
                    && t.IsGenericTypeDefinition 
                    && t.GetMethods().Any(m => m.GetCustomAttributes(inherit: false).Any(a => a is TestAttribute))
            )
            .ToArray();

        var expectedTestTypes = testCaseClasses.AsParallel()
            .SelectMany(this.GetPossibleGenericInstantiations)
            .ToArray();

        var combinatorialTestsFile = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "Tests", "CombinatorialTests.cs"));

        var expectedTestContents =
$@"// AUTO-GENERATED
using Medallion.Threading.Tests.Data;
using NUnit.Framework;

{string.Join(
Environment.NewLine + Environment.NewLine,
expectedTestTypes.Select(GetTestClassDeclaration)
    .GroupBy(t => t.@namespace, t => t.declaration)
    .OrderBy(g => g.Key)
    .Select(g =>
$@"namespace {g.Key}
{{
{string.Join(Environment.NewLine, g.OrderBy(s => s).Select(s => "    " + s))}
}}")
)}";

        var existingContents = File.Exists(combinatorialTestsFile) ? File.ReadAllText(combinatorialTestsFile) : null;
        if (NormalizeWhitespace(expectedTestContents) != NormalizeWhitespace(existingContents))
        {
            File.WriteAllText(combinatorialTestsFile, expectedTestContents);
            Assert.Fail("Updated " + combinatorialTestsFile
                + $"**** EXPECTED **** \r\n{expectedTestContents}\r\n **** FOUND **** {existingContents ?? "NULL"}");
        }

        static string? NormalizeWhitespace(string? code) => code?.Trim().Replace("\r\n", "\n");
    }
    
    [Test]
    public void TestTestNamespaces()
    {
        // these can be auto-added by VS but they can mess up our SetUpFixtures
        var badNamespaceSegments = new[] { "Tests.Tests", "AbstractTestCases", "Infrastructure" };
        Assert.That(this.GetType().Assembly.GetTypes().Where(t => t.Namespace != null && badNamespaceSegments.Any(s => t.Namespace.Contains(s))), Is.Empty);
    }

    [Test]
    public void TestTestNamespacesAreCoveredByGitHubActions()
    {
        var workflowFile = FindGithubActionsWorkflowFile();

        var workflow = File.ReadAllText(workflowFile!);
        var testNamespaces = this.GetType().Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.Namespace?.StartsWith(TestRootNamespace, StringComparison.Ordinal) == true)
            .Where(t => t.GetMethods().Any(m => m.GetCustomAttributes(inherit: false).Any(a => a is TestAttribute || a is TestCaseAttribute || a is TestCaseSourceAttribute)))
            .Select(t => t.Namespace!)
            .Distinct()
            .OrderBy(ns => ns)
            .ToArray();
        var uncoveredNamespaces = testNamespaces
            .Where(ns => !workflow.Contains($"FullyQualifiedName~{ns}", StringComparison.Ordinal))
            .ToArray();

        Assert.That(uncoveredNamespaces, Is.Empty, "These test namespaces are not covered by a GitHub Actions FullyQualifiedName filter");

        static string FindGithubActionsWorkflowFile()
        {
            for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); directory != null; directory = directory.Parent)
            {
                var workflowFile = Path.Combine(directory.FullName, ".github", "workflows", "tests.yml");
                if (File.Exists(workflowFile)) { return workflowFile; }
            }

            Assert.Fail("Could not find workflow file starting at " + TestContext.CurrentContext.TestDirectory);
            throw null!; // satisfy compiler
        }
    }

    private static (string declaration, string @namespace) GetTestClassDeclaration(Type testClassType)
    {
        static string GetTestClassName(Type type)
        {
            return type.IsGenericType
                ? $"{RemoveProviderSuffix(RemoveGenericMarkers(type.Name))}_{string.Join("_", type.GetGenericArguments().Select(GetTestClassName))}"
                : RemoveProviderSuffix(type.Name);

            static string RemoveProviderSuffix(string name)
            {
                var ProviderSuffix = "Provider";
                return name.EndsWith(ProviderSuffix) ? name.Substring(0, name.Length - ProviderSuffix.Length) : name;
            }
        }

        static string GetCSharpName(Type type)
        {
            return type.IsGenericType
                ? $"{RemoveGenericMarkers(type.Name)}<{string.Join(", ", type.GetGenericArguments().Select(GetCSharpName))}>"
                : type.Name;
        }

        // remove words that are very common and therefore don't add much to the name
        var testClassName = Regex.Replace(GetTestClassName(testClassType), "Distributed|Lock|Testing|TestCases", string.Empty) + "Test";

        var supportsContinuousIntegrationAttributes = TraverseDepthFirst(testClassType, t => t.GetGenericArguments())
            .Where(t => t != testClassType)
            .Select(a => a.GetCustomAttribute<SupportsContinuousIntegrationAttribute>())
            .ToArray();
        var categoryAttribute = supportsContinuousIntegrationAttributes.Any(a => a == null) ? string.Empty
            : supportsContinuousIntegrationAttributes.Any(a => a!.WindowsOnly) ? "[Category(\"CIWindows\")] "
            : "[Category(\"CI\")] ";
        
        var declaration = $@"{categoryAttribute}public class {testClassName} : {GetCSharpName(testClassType)} {{ }}";

        var namespaces = TraverseDepthFirst(testClassType, t => t.GetGenericArguments())
            .Select(t => t.Namespace ?? string.Empty)
            .Distinct()
            .Where(ns => ns.StartsWith(TestRootNamespace))
            .ToList();
        if (namespaces.Count > 1) { namespaces.RemoveAll(ns => ns == TestRootNamespace); }
        if (namespaces.Count > 1) { namespaces.RemoveAll(ns => ns.EndsWith(".Data") || ns.EndsWith(".Composites")); }
        if (namespaces.Count > 1) { Assert.Fail(string.Join(", ", namespaces)); }
        if (namespaces.Count == 0) { Assert.Fail($"No namespace determined for {testClassType}"); }
        return (declaration, namespaces.Single());
    }

    private static string RemoveGenericMarkers(string name) => Regex.Replace(name, @"`\d+", string.Empty);

    private static readonly ConcurrentDictionary<Type, Type[]> PossibleGenericInstantiationsCache = new();

    private Type[] GetPossibleGenericInstantiations(Type genericTypeDefinition)
    {
        if (PossibleGenericInstantiationsCache.TryGetValue(genericTypeDefinition, out var cached)) { return cached; }

        var genericParameterTypes = genericTypeDefinition.GetGenericArguments()
            .Select(this.GetTypesForGenericParameter)
            .ToArray();
        // Re-check the cache since we may have computed the result in the call to GetTypesForGenericParameter
        if (PossibleGenericInstantiationsCache.TryGetValue(genericTypeDefinition, out cached)) { return cached; }

        var allCombinations = TraverseDepthFirst(
                root: (index: 0, value: Enumerable.Empty<Type>()),
                children: t => t.index == genericParameterTypes.Length
                    ? Enumerable.Empty<(int index, IEnumerable<Type> value)>()
                    : genericParameterTypes[t.index].Select(type => (index: t.index + 1, value: t.value.Append(type)))
            )
            .Where(t => t.index == genericParameterTypes.Length)
            .Select(t => MakeGenericTypeOrDefault(genericTypeDefinition, t.value.ToArray()))
            .Where(t => t != null).Select(t => t!)
            .ToArray();
        PossibleGenericInstantiationsCache.TryAdd(genericTypeDefinition, allCombinations);
        return allCombinations;
    }

    private static readonly IReadOnlyList<Type> GenericParameterTypeCandidates = typeof(TestSetupTest).Assembly
        .GetTypes()
        .Where(t => !t.IsNestedPrivate && !t.IsAbstract)
        .ToArray();

    private Type[] GetTypesForGenericParameter(Type genericParameter)
    {
        var constraints = genericParameter.GetGenericParameterConstraints();
        return GenericParameterTypeCandidates
            // This doesn't support all fancy constraints like class or new()
            // see https://stackoverflow.com/questions/4864496/checking-if-an-object-meets-a-generic-parameter-constraint.
            // It also does attempt to enforce cross-constraint rules (e. g. T : Foo[V]). The idea is to identify cases 
            // that might match
            .Where(t => constraints.All(c => IsDerivedFromOrDerivedFromGenericOf(derived: t, @base: c)))
            .SelectMany(t => t.IsGenericTypeDefinition ? this.GetPossibleGenericInstantiations(t) : new[] { t })
            .ToArray();
    }

    /// <summary>
    /// Attempts to construct a generic type. While we do filter down the types we try based on the generic constraints,
    /// we currently make no attempt to do cross-generic-parameter optimization such as when one generic constraint is
    /// dependent on another generic parameter (e. g. T : Foo[V]). In these cases, we fall back to the native validation
    /// </summary>
    private static Type? MakeGenericTypeOrDefault(Type genericTypeDefininition, Type[] genericArguments)
    {
        try { return genericTypeDefininition.MakeGenericType(genericArguments); }
        catch (ArgumentException) { return null; }
    }

    private static bool IsDerivedFromOrDerivedFromGenericOf(Type derived, Type @base)
    {
        if (@base.IsAssignableFrom(derived)) { return true; }
        if (!@base.IsGenericType) { return false; }

        var baseDefinition = @base.GetGenericTypeDefinition();
        return TraverseAlong(derived, t => t.BaseType)
            .Concat(derived.GetInterfaces())
            .Any(t => t.IsConstructedGenericType && t.GetGenericTypeDefinition() == baseDefinition);
    }

    // simplified versions of Traverse methods since Traverse is not strong-named

    private static IEnumerable<T> TraverseDepthFirst<T>(T root, Func<T, IEnumerable<T>> children)
    {
        yield return root;

        var stack = new Stack<IEnumerator<T>>();
        stack.Push(children(root).GetEnumerator());

        try
        {
            while (true)
            {
                if (stack.Peek().MoveNext())
                {
                    yield return stack.Peek().Current;
                    stack.Push(children(stack.Peek().Current).GetEnumerator());
                }
                else
                {
                    stack.Peek().Dispose();
                    stack.Pop();
                    if (stack.Count == 0) { break; }
                }
            }
        }
        finally
        {
            while (stack.Count > 0) { stack.Pop().Dispose(); }
        }
    }

    private static IEnumerable<T> TraverseAlong<T>(T? root, Func<T, T?> next)
        where T : class
    {
        for (var node = root; node != null; node = next(node))
        {
            yield return node;
        }
    }
}
#endif