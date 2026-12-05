using System.Text.RegularExpressions;
using FluentAssertions;
using k8s.Models;

namespace SingletonOperator.Core.Tests;

public sealed class ValidationTests
{
    [Theory]
    [InlineData("2Gi")]
    [InlineData("100Mi")]
    [InlineData("1.5G")]
    [InlineData("500M")]
    [InlineData("1e9")]
    [InlineData("1E3")]
    [InlineData(".5Gi")]
    [InlineData("1024")]
    public void Valid_quantities_match_the_CRD_pattern_and_parse(string size)
    {
        Regex.IsMatch(size, SingletonConstants.QuantityPattern).Should().BeTrue();
        var parse = () => new ResourceQuantity(size).ToDecimal();
        parse.Should().NotThrow();
    }

    [Theory]
    [InlineData("1.2.3Gi")]
    [InlineData("1e")]
    [InlineData("1GiGi")]
    [InlineData("5kK")]
    [InlineData("2gi")]
    [InlineData("-1Gi")]
    [InlineData("Gi")]
    [InlineData("")]
    public void Malformed_quantities_are_rejected_by_the_CRD_pattern(string size)
    {
        Regex.IsMatch(size, SingletonConstants.QuantityPattern).Should().BeFalse();
    }
}

public sealed class QuantityJsonTests
{
    [Fact]
    public void Integer_quantities_from_the_api_server_deserialize()
    {
        // The CRD allows `cpu: 1` (int-or-string); custom resources keep it as a JSON number.
        var resources = k8s.KubernetesJson.Deserialize<V1ResourceRequirements>("""{"limits":{"cpu":1,"nvidia.com/gpu":2},"requests":{"memory":"64Mi"}}""");

        resources.Limits["cpu"].ToDecimal().Should().Be(1m);
        resources.Limits["nvidia.com/gpu"].ToDecimal().Should().Be(2m);
        resources.Requests["memory"].ToString().Should().Be("64Mi");
    }
}
