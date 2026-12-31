using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ImageFormatter.AspNetCore.Tests;

public sealed partial class ServerTests
{
    [TestMethod]
    public void EmptyObjectAndNullHaveTheSameProviderValue()
    {
        using var config = new ConfigurationManager();
        config.AddJsonStream(new MemoryStream("""{"Object":{},"Null":null,"Array":[]}"""u8.ToArray()));
        Assert.AreEqual(3, config.GetChildren().Count());
        Assert.IsNull(config["Object"]);
        Assert.IsNull(config["Null"]);
        Assert.AreEqual("", config["Array"]);
    }

    [TestMethod]
    public void UnlimitedDisablesExpiry()
    {
        using var server = Server(json: """
            {"ImageFormatter":{"Cache":{"MaxAge":"unlimited"}}}
            """);
        Assert.IsNull(server.Services.GetRequiredService<IOptions<ImageFormatterOptions>>().Value.Cache.MaxAge);
    }

    [TestMethod]
    [DataRow("ImageFormatter", "42")]
    [DataRow("ImageFormatter:Presets:foo", "42")]
    [DataRow("ImageFormatter:Presets:foo", "{}")]
    [DataRow("ImageFormatter:Presets:foo:Width", "{}")]
    [DataRow("ImageFormatter:MaxSourceBytes", "{}")]
    [DataRow("ImageFormatter:MaxSourceBytes", "[]")]
    [DataRow("ImageFormatter:MaxSourceBytes", "null")]
    [DataRow("ImageFormatter:Cache:Enabled", "{\"Typo\":3}")]
    [DataRow("ImageFormatter:Cache:Typo", "3")]
    [DataRow("ImageFormatter:ParameterAliases:w", "{\"x\":3}")]
    [DataRow("ImageFormatter:ParameterAliases:w", "\"Width,Height\"")]
    [DataRow("ImageFormatter:SigningKeys:0", "{\"x\":3}")]
    [DataRow("ImageFormatter:Placeholder:Text", "[]")]
    [DataRow("ImageFormatter:ParameterNames:Width", "\" \"")]
    [DataRow("ImageFormatter:Presets", "[{\"Width\":3}]")]
    [DataRow("ImageFormatter:ParameterAliases", "[\"Width\"]")]
    public void MalformedSettingNamesFullPath(string path, string value)
    {
        foreach (var segment in path.Split(':').Reverse())
        {
            value = "{" + JsonSerializer.Serialize(segment) + ":" + value + "}";
        }
        var error = Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var server = Server(json: value);
        });
        StringAssert.Contains(error.Message, path);
    }

    [TestMethod]
    public void EveryOptionRejectsWrongShape()
    {
        Visit(typeof(ImageFormatterOptions), "ImageFormatter");

        void Visit(Type type, string path)
        {
            if (type.IsValueType || type == typeof(string))
            {
                MalformedSettingNamesFullPath(path, "{\"Typo\":3}");
                return;
            }
            MalformedSettingNamesFullPath(path, "42");
            if (type.IsArray)
            {
                Visit(type.GetElementType()!, path + ":0");
            }
            else if (type.IsGenericType)
            {
                var arguments = type.GetGenericArguments();
                Visit(arguments[1], path + (arguments[0].IsEnum ? ":Width" : ":entry"));
            }
            else
            {
                foreach (var property in type.GetProperties())
                {
                    Visit(property.PropertyType, path + ":" + property.Name);
                }
            }
        }
    }

    [TestMethod]
    public void CodeCannotRegisterEmptyPreset()
    {
        var error = Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var server = Server(o => o.Presets["none"] = new());
        });
        StringAssert.Contains(error.Message, "Presets:none");
    }

    [TestMethod]
    [DataRow("MaxSizeBytes", "0")]
    [DataRow("MinAge", "\"-00:00:01\"")]
    [DataRow("MaxAge", "\"00:00:01\"")]
    public void InvalidCacheOptionGivesTheDocumentedException(string name, string value)
    {
        var error = Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var server = Server(json: "{\"ImageFormatter\":{\"Cache\":{\"" + name + "\":" + value + "}}}");
        });
        StringAssert.Contains(error.Message, "Cache." + name);
    }

    [TestMethod]
    public async Task MissingReplacementIsCaseSensitive()
    {
        using var server = Server(o => o.MissingImagePath = "/img/Missing");
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/img/missing");
        Assert.AreEqual("/img/Missing", response.Headers.Location!.OriginalString);
        CollectionAssert.AreEqual(Photo, await client.GetByteArrayAsync(response.Headers.Location));
    }

    [TestMethod]
    public async Task NamesMayConsistOfDigits()
    {
        using var server = Server(json: """
            {"ImageFormatter":{"Presets":{"100":{"Width":24,"Format":"WebP"}},"ParameterAliases":{"200":"Preset"}}}
            """);
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/img/photo?200=100");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task ReplacementKeepsLiteralEscapes()
    {
        using var server = Server(o => o.MissingImagePath = "/img/a%20b é");
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/img/missing?width=8");
        Assert.AreEqual("/img/a%2520b%20%C3%A9?width=8", response.Headers.Location!.OriginalString);
        using var replacement = await client.GetAsync("/img/a%2520b%20%C3%A9");
        Assert.AreEqual(HttpStatusCode.OK, replacement.StatusCode);
    }
}
