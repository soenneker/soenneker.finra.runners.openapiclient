using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Soenneker.Finra.Runners.OpenApiClient.Utils;

namespace Soenneker.Finra.Runners.OpenApiClient.Tests;

public sealed class FinraOpenApiClientRunnerTests
{
    [Test]
    public async Task ParsesReferenceAndBlocksContractLoss()
    {
        using var document = new global::AngleSharp.Html.Parser.HtmlParser().ParseDocument("""
            <div><table><tr><th>group</th><th>dataset</th></tr><tr><td>market</td><td>trades</td></tr></table>
            GET /data/group/{group}/name/{dataset} POST /data/group/{group}/name/{dataset}</div>
            """);
        var catalog = new DatasetCatalog();
        catalog.Add(document.DocumentElement, JsonNode.Parse("""{"fields":[{"name":"price","type":"Number"}]}""")!.AsObject());
        JsonObject spec = catalog.Build();
        await Assert.That(spec["components"]!["schemas"]!["MarketTradesRecord"]!["properties"]!["price"]!["type"]!.ToString()).IsEqualTo("number");
        await Assert.That(spec["paths"]!["/data/group/market/name/trades"]!["post"]!["requestBody"]).IsNotNull();
        ContractGuard.Validate(spec, null);
        JsonObject next = spec.DeepClone().AsObject();
        ContractGuard.Validate(next, spec);
        next["paths"] = new JsonObject { ["/other"] = JsonNode.Parse("""{"get":{"responses":{"200":{"description":"OK"}}}}""") };
        await Assert.That(() => ContractGuard.Validate(next, spec)).Throws<InvalidDataException>();
    }
}




