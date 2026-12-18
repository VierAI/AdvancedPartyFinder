using System.Reflection;

namespace AdvancedPartyFinder.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class FactAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public sealed class TheoryAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class InlineDataAttribute(params object?[] data) : Attribute
{
    public object?[] Data { get; } = data;
}

public sealed class AssertionException(string message) : Exception(message);

public static class TestAssert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
            throw new AssertionException(message ?? "Expected condition to be true, but was false.");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
            throw new AssertionException(message ?? "Expected condition to be false, but was true.");
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
            throw new AssertionException(message ?? $"Expected null, but got <{value}>.");
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
            throw new AssertionException(message ?? "Expected non-null value, but got null.");
    }

    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException($"Expected <{expected}>, but got <{actual}>.");
    }

    public static void Contains<T>(T expected, IEnumerable<T> collection)
    {
        if (!collection.Contains(expected))
            throw new AssertionException($"Expected collection to contain <{expected}>.");
    }

    public static T Single<T>(IEnumerable<T> collection, Func<T, bool>? predicate = null)
    {
        var matches = (predicate is null ? collection : collection.Where(predicate)).ToList();
        if (matches.Count != 1)
            throw new AssertionException($"Expected single matching item, but found {matches.Count}.");
        return matches[0];
    }
}

public static class Program
{
    public static int Main()
    {
        var passed = 0;
        var failed = 0;
        var assembly = typeof(Program).Assembly;

        foreach (var type in assembly.GetTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            if (type.IsAbstract || type.IsInterface)
                continue;

            var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            foreach (var method in methods)
            {
                var isFact = method.GetCustomAttribute<FactAttribute>() is not null;
                var isTheory = method.GetCustomAttribute<TheoryAttribute>() is not null;
                if (!isFact && !isTheory)
                    continue;

                if (isFact)
                {
                    RunCase(type, method, null, ref passed, ref failed);
                }

                if (isTheory)
                {
                    var cases = method.GetCustomAttributes<InlineDataAttribute>().ToList();
                    if (cases.Count == 0)
                    {
                        Console.WriteLine($"[FAIL] {type.Name}.{method.Name}: Theory has no InlineData attributes.");
                        failed++;
                    }
                    else
                    {
                        for (var i = 0; i < cases.Count; i++)
                        {
                            RunCase(type, method, cases[i].Data, ref passed, ref failed, i + 1);
                        }
                    }
                }
            }
        }

        Console.WriteLine($"Test summary: {passed} passed, {failed} failed, {passed + failed} total.");
        return failed == 0 ? 0 : 1;
    }

    private static void RunCase(
        Type type,
        MethodInfo method,
        object?[]? args,
        ref int passed,
        ref int failed,
        int? caseIndex = null)
    {
        var label = caseIndex.HasValue
            ? $"{type.Name}.{method.Name} [case {caseIndex.Value}]"
            : $"{type.Name}.{method.Name}";

        try
        {
            var instance = Activator.CreateInstance(type);
            method.Invoke(instance, args);
            Console.WriteLine($"[PASS] {label}");
            passed++;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            Console.WriteLine($"[FAIL] {label}: {ex.InnerException.Message}");
            failed++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] {label}: {ex.Message}");
            failed++;
        }
    }
}
