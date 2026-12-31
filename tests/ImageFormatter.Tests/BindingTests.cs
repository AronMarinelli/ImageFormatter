using Microsoft.Extensions.Configuration;

namespace ImageFormatter.Tests;

[TestClass]
public sealed class BindingTests
{
    private static IConfigurationBuilder Files() => new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json");

    private static IEnumerable<ImageFormatterOptions> BindBoth(IConfiguration section)
    {
        foreach (bool strict in new[] { false, true })
        {
            ImageFormatterOptions options = new();
            section.Bind(options, binder => binder.ErrorOnUnknownConfiguration = strict);
            yield return options;
            yield return section.Get<ImageFormatterOptions>(binder => binder.ErrorOnUnknownConfiguration = strict)!;
        }
    }

    [TestMethod]
    [DataRow("Missing", true, true, true)]
    [DataRow("All", true, true, true)]
    [DataRow("Null", false, false, false)]
    [DataRow("None", false, false, false)]
    [DataRow("One", true, false, false)]
    [DataRow("Two", false, true, true)]
    [DataRow("Shorter", true, false, false)]
    [DataRow("Clear", false, false, false)]
    [DataRow("Longer", false, true, true)]
    public void FilePermissions(string section, bool preset, bool width, bool quality)
    {
        var config = Files().AddJsonFile("appsettings.override.json").Build();
        CheckPermissions(config.GetSection(section), preset, width, quality);
    }

    [TestMethod]
    public void EnvironmentReplacesFile()
    {
        string prefix = $"ImageFormatter_{Guid.NewGuid():N}_";
        string name = prefix + "Two__AllowedParameters";
        try
        {
            Environment.SetEnvironmentVariable(name, "preset");
            var config = Files().AddEnvironmentVariables(prefix).Build();
            CheckPermissions(config.GetSection("Two"), true, false, false);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    private static void CheckPermissions(IConfiguration section, bool preset, bool width, bool quality)
    {
        foreach (var options in BindBoth(section))
        {
            options.Presets.Add("Tiny", new() { Width = 4 });
            var parser = new ImageRequestParser(options);
            Assert.AreEqual(width, parser.TryParse([new("width", "1")], out _, out var error));
            if (!width)
            {
                Assert.AreEqual(RequestErrorKind.NotPermitted, error?.Kind);
            }
            Assert.AreEqual(quality, parser.TryParse([new("quality", "3")], out _, out _));
            Assert.AreEqual(preset, parser.TryParse([new("preset", "Tiny")], out var request, out _));
            if (preset)
            {
                Assert.AreEqual(4, request?.Width);
            }
        }
    }

    [TestMethod]
    [DataRow("Earlier")]
    [DataRow("EarlierObject")]
    public void EarlierTextMasksChildrenEvenInStrictMode(string name)
    {
        var section = Files().AddJsonFile("appsettings.override.json").Build().GetSection(name);
        Assert.IsTrue(section.GetSection("AllowedParameters").GetChildren().Any());
        foreach (var options in BindBoth(section))
        {
            Assert.AreEqual(ImageParameters.Height, options.AllowedParameters);
        }
    }

    [TestMethod]
    public void MappingsMergeByKey()
    {
        var section = Files().AddJsonFile("appsettings.override.json").Build().GetSection("Mappings");
        foreach (var options in BindBoth(section))
        {
            Assert.AreEqual(ImageParameters.Preset | ImageParameters.Background, options.AllowedParameters);
            Assert.AreEqual(ImageParameters.Background, options.ParameterAliases["bgcolor"]);
            Assert.AreEqual(ImageParameters.Width, options.ParameterAliases["x"]);
            Assert.AreEqual("size", options.ParameterNames[ImageParameters.Width]);
            Assert.AreEqual("tall", options.ParameterNames[ImageParameters.Height]);
            var parser = new ImageRequestParser(options);
            Assert.IsTrue(parser.TryParse([new("bgcolor", "red")], out _, out _));
            Assert.IsFalse(parser.TryParse([new("size", "1")], out _, out _));
            Assert.IsFalse(parser.TryParse([new("tall", "1")], out _, out _));
        }
    }

    [TestMethod]
    [DataRow("BadAlias")]
    [DataRow("Array")]
    [DataRow("Nested")]
    [DataRow("Object")]
    public void StrictModeRejectsSilentBindingLoss(string name)
    {
        var section = Files().Build().GetSection(name);
        ImageFormatterOptions bound = new();
        section.Bind(bound);
        foreach (var options in new[] { bound, section.Get<ImageFormatterOptions>()! })
        {
            Assert.AreEqual(ImageParameters.All, options.AllowedParameters);
            Assert.IsEmpty(options.ParameterAliases);
        }
        AssertBindingFails(section, true);
    }

    [TestMethod]
    [DataRow("Empty")]
    [DataRow("EmptyArray")]
    [DataRow("Unknown")]
    [DataRow("Hyphen")]
    [DataRow("Separator")]
    public void InvalidPermissionText(string name)
    {
        var section = Files().Build().GetSection(name);
        AssertBindingFails(section, false);
        AssertBindingFails(section, true);
    }

    private static void AssertBindingFails(IConfiguration section, bool strict)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            section.Bind(new ImageFormatterOptions(), binder => binder.ErrorOnUnknownConfiguration = strict));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            section.Get<ImageFormatterOptions>(binder => binder.ErrorOnUnknownConfiguration = strict));
    }

    [TestMethod]
    [DataRow("MixedFormat", "Tiny", "format")]
    [DataRow("MixedFit", "Tiny", "fit")]
    public void InvalidSettingsIdentifyEntry(string name, string entry, string detail)
    {
        foreach (var options in BindBoth(Files().Build().GetSection(name)))
        {
            var error = Assert.ThrowsExactly<ArgumentException>(() => new ImageRequestParser(options));
            StringAssert.Contains(error.Message, entry);
            StringAssert.Contains(error.Message, detail);
        }
    }

    [TestMethod]
    public void EmptyObjectLeavesPresetPropertyUnset()
    {
        foreach (var options in BindBoth(Files().Build().GetSection("Unset")))
        {
            Assert.IsNull(options.Presets["Tiny"].Width);
        }
    }
}
