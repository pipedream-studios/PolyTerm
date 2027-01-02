using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Engine.Tests;

public sealed class KnownSecretsTests
{
    [Fact]
    public void Find_GivesEveryPlaceAKnownSecretIsIn()
    {
        var known = new KnownSecrets();
        known.Add("s3cret");
        known.AddUtf8("påssord"u8);

        known.Find("s3cret and påssord, s3cret").Should().BeEquivalentTo([(0, 6), (11, 7), (20, 6)]);
        known.Find("S3CRET s3cre").Should().BeEmpty();
        known.Find("").Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("root1")]
    [InlineData("        ")]
    public void WhatWouldMatchOrdinaryText_IsNotKept(string secret)
    {
        var known = new KnownSecrets();
        known.Add(secret);

        known.Find($"x{secret}y").Should().BeEmpty();
    }
}
