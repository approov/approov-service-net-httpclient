using Approov.Util.HttpSfv;
using Approov.Util.Sig;
using Xunit;

namespace Approov.Tests;

public class SignatureParametersTests
{
    [Fact]
    public void AddComponentIdentifier_AppearsInToComponentValue()
    {
        var sp = new SignatureParameters();
        sp.AddComponentIdentifier(new StringItem("@method"));
        var inner = sp.ToComponentValue();
        Assert.Single(inner);
        Assert.Equal("@method", inner[0].Value);
    }

    [Fact]
    public void AddParameter_AppendedToComponentValue()
    {
        var sp = new SignatureParameters();
        sp.AddParameter("created", 1735000000L);
        var inner = sp.ToComponentValue();
        Assert.Empty(inner); // no component identifiers
        // Parameters are on SignatureParameters itself, not on inner list items
        Assert.Equal("1735000000", sp.GetParameterValue("created")?.ToString());
    }

    [Fact]
    public void ToComponentValue_MultipleIdentifiers_PreservesOrder()
    {
        var sp = new SignatureParameters();
        sp.AddComponentIdentifier(new StringItem("@method"));
        sp.AddComponentIdentifier(new StringItem("@path"));
        sp.AddComponentIdentifier(new StringItem("@authority"));
        var inner = sp.ToComponentValue();
        Assert.Equal(3, inner.Count);
        Assert.Equal("@method", inner[0].Value);
        Assert.Equal("@path", inner[1].Value);
        Assert.Equal("@authority", inner[2].Value);
    }

    [Fact]
    public void AddParameter_DuplicateKey_ReplacesExistingValue()
    {
        var sp = new SignatureParameters();
        sp.AddParameter("alg", "old");
        sp.AddParameter("alg", "new");

        Assert.Equal("new", sp.GetParameterValue("alg"));
        Assert.Single(sp.GetParameters());
    }

    [Fact]
    public void AddComponentIdentifier_AlreadyCovered_IsNotAddedAgain()
    {
        // RFC 9421 section 2: a component identifier occurs only once in the covered
        // components, and the order of its parameters makes no difference.
        var sp = new SignatureParameters();
        sp.AddComponentIdentifier(new StringItem("authorization"));
        sp.AddComponentIdentifier(new StringItem("authorization"));
        sp.AddComponentIdentifier(new StringItem("x-a", new[] { ("key", "k"), ("tr", "t") }));
        sp.AddComponentIdentifier(new StringItem("x-a", new[] { ("tr", "t"), ("key", "k") }));

        Assert.Equal(new[] { "authorization", "x-a" },
            sp.ToComponentValue().Select(item => item.Value));
    }

    [Fact]
    public void AddComponentIdentifier_SameNameWithOtherParameters_IsAdded()
    {
        var sp = new SignatureParameters();
        sp.AddComponentIdentifier(new StringItem("@query-param", new[] { ("name", "a") }));
        sp.AddComponentIdentifier(new StringItem("@query-param", new[] { ("name", "b") }));
        sp.AddComponentIdentifier(new StringItem("@query-param"));

        Assert.Equal(3, sp.ToComponentValue().Count);
    }
}
