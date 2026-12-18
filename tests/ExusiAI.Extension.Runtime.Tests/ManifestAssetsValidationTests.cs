using System.Collections.Immutable;
using Xunit;
using ExusiAI.Extension.Abstractions;

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class ManifestAssetsValidationTests
{
    private static PackageManifest ManifestWithAssets(PackageAssets? assets) => new()
    {
        SchemaVersion = ManifestValidator.SupportedSchemaVersion,
        Id = "exusiai.sample-package",
        Type = PackageType.Plugin,
        DisplayName = "Sample",
        Version = "1.0.0",
        ApiVersion = "1",
        Publisher = "ExusiAI",
        MinimumHostVersion = "0.3.0",
        Assets = assets!,
    };

    [Fact]
    public void Validate_ReturnsFailureInsteadOfThrowing_WhenAssetsIsNull()
    {
        var manifest = ManifestWithAssets(null);
        var validator = new ManifestValidator();

        var result = validator.Validate(manifest, "C:\\packages\\exusiai.sample-package");

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Code == "invalid-assets");
    }

    [Fact]
    public void Validate_StillAcceptsEmptyAssets()
    {
        var manifest = ManifestWithAssets(PackageAssets.Empty);
        var validator = new ManifestValidator();

        var result = validator.Validate(manifest, "C:\\packages\\exusiai.sample-package");

        Assert.DoesNotContain(result.Errors, error => error.Code == "invalid-assets");
    }

    [Theory]
    [InlineData("../../settings")]
    [InlineData("..\\settings")]
    [InlineData("exusiai/evil")]
    [InlineData("../settings")]
    [InlineData("")]
    [InlineData(null)]
    public void IsValidPackageId_RejectsPathTraversal(string? id)
    {
        Assert.False(ManifestValidator.IsValidPackageId(id));
    }

    [Theory]
    [InlineData("exusiai.homework-board")]
    [InlineData("exusiai.roll-call")]
    [InlineData("acme.tool")]
    public void IsValidPackageId_AcceptsNamespaceLikeIds(string id)
    {
        Assert.True(ManifestValidator.IsValidPackageId(id));
    }
}
