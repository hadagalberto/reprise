using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace Reprise.NUnit;

/// <summary>Creates cassette fixtures from the active NUnit test.</summary>
public static class Cassette
{
    /// <summary>Uses the current class, method and test-case arguments as the cassette identity.</summary>
    public static CassetteFixture ForCurrentTest(string? directory = null, [CallerFilePath] string callerFilePath = "")
    {
        var context = TestContext.CurrentContext;
        var test = context.Test;
        if (test.ClassName is not { } className || test.MethodName is not { } methodName || test.IsSuite)
        {
            throw new InvalidOperationException("A running NUnit test case is required.");
        }
        return new CassetteFixture(FrameworkIdentity.Name(className, methodName, test.Arguments),
            directory, callerFilePath, TestContext.Out.WriteLine);
    }
}
