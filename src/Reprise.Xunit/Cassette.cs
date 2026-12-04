using System.Runtime.CompilerServices;
using Xunit;
using Xunit.v3;

namespace Reprise.Xunit;

/// <summary>Creates cassette fixtures from the active xUnit v3 test.</summary>
public static class Cassette
{
    /// <summary>Uses the current class, method and theory arguments as the cassette identity.</summary>
    public static CassetteFixture ForCurrentTest(string? directory = null, [CallerFilePath] string callerFilePath = "")
    {
        var context = TestContext.Current;
        if (context.Test is not IXunitTest test || context.TestOutputHelper is not { } output)
        {
            throw new InvalidOperationException("A running xUnit v3 test and its output helper are required.");
        }
        string name = FrameworkIdentity.Name(test.TestMethod.TestClass.TestClassName, test.TestMethod.MethodName, test.TestMethodArguments);
        return new CassetteFixture(name, directory, callerFilePath, output.WriteLine);
    }
}
