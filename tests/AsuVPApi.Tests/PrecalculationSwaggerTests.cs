using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi.Any;
using Swashbuckle.AspNetCore.Swagger;
using Xunit;

namespace AsuVPApi.Tests;

public class PrecalculationSwaggerTests
{
    [Fact]
    public void GeneratedDocumentDescribesInputsOutputAndActualAccessRules()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => {
            builder.UseEnvironment("Testing");
            builder.ConfigureLogging(logging => logging.ClearProviders());
        });
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var document = scope.ServiceProvider.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths["/api/v1/precalculations"].Operations[Microsoft.OpenApi.Models.OperationType.Get];
        Assert.Contains("precalculations", operation.Description);
        Assert.Contains("IsDeleted = 0", operation.Description);
        Assert.Equal(11, operation.Parameters.Count);
        Assert.All(operation.Parameters, parameter => {
            Assert.False(string.IsNullOrWhiteSpace(parameter.Description));
            Assert.False(parameter.Required);
        });
        var inputs = operation.Parameters.ToDictionary(parameter => parameter.Name);
        Assert.Equal(1m, inputs["page"].Schema.Minimum);
        Assert.Equal(100m, inputs["pageSize"].Schema.Maximum);
        Assert.Equal(20, ((OpenApiInteger)inputs["pageSize"].Schema.Default).Value);
        Assert.Equal(200, inputs["stationFrom"].Schema.MaxLength);
        Assert.Equal(200, inputs["stationTo"].Schema.MaxLength);
        Assert.Equal(4, inputs["sort"].Schema.Enum.Count);
        Assert.Equal(3, inputs["agreementStatus"].Schema.Enum.Count);
        Assert.Equal(200, inputs["agreement"].Schema.MaxLength);
        Assert.Equal("date", inputs["from"].Schema.Format);
        Assert.Equal("uuid", inputs["companyId"].Schema.Format);
        Assert.Contains("AGREEMENT-TEO", inputs["companyId"].Description);
        Assert.Contains("precalculations", operation.Responses["403"].Description);
        Assert.Contains("SLP", operation.Responses["503"].Description);
        Assert.True(operation.Responses.ContainsKey("429"));
        Assert.True(operation.Responses["200"].Headers.ContainsKey("Server-Timing"));
        var page = document.Components.Schemas["PrecalculationPage"];
        var row = document.Components.Schemas["PrecalculationRow"];
        Assert.Equal(4, page.Properties.Count);
        Assert.Equal(18, row.Properties.Count);
        Assert.All(page.Properties.Values.Concat(row.Properties.Values), property =>
            Assert.False(string.IsNullOrWhiteSpace(property.Description)));
        var example = (OpenApiObject)operation.Responses["200"].Content["application/json"].Example;
        var exampleRow = (OpenApiObject)((OpenApiArray)example["items"])[0];
        Assert.Equal(row.Properties.Keys.Order(), exampleRow.Keys.Order());
        var linkedAgreement = document.Components.Schemas["PrecalculationAgreement"];
        Assert.Equal(4, linkedAgreement.Properties.Count);
        Assert.All(linkedAgreement.Properties.Values, property => Assert.False(string.IsNullOrWhiteSpace(property.Description)));
        var agreement = document.Components.Schemas["ContractRow"];
        foreach (var field in new[] { "agreementNumber", "agreementDate", "agreementName", "customerName", "performerName" })
            Assert.True(agreement.Properties.ContainsKey(field));
        foreach (var oldField in new[] { "number", "date", "name", "customer", "performer" })
            Assert.False(agreement.Properties.ContainsKey(oldField));
    }
}
