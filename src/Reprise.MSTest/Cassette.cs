using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Reprise.MSTest;

/// <summary>Creates cassette fixtures from a per-test MSTest context.</summary>
public static class Cassette
{
    /// <summary>Uses the current class, method and data row as the cassette identity.</summary>
    public static CassetteFixture ForCurrentTest(TestContext context, string? directory = null, [CallerFilePath] string callerFilePath = "")
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.FullyQualifiedTestClassName is not { } className || context.TestName is not { } methodName)
        {
            throw new InvalidOperationException("A running MSTest test case is required.");
        }
        return new CassetteFixture(FrameworkIdentity.Name(className, methodName, context.TestData ?? []),
            directory, callerFilePath, context.WriteLine);
    }
}
