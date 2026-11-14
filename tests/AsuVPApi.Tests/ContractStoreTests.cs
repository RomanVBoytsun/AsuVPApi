using AsuVPApi.Sample.Counterparties;
using AsuVPApi.Sample.Contracts;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AsuVPApi.Tests;

public class ContractStoreTests
{
    [Fact]
    public async Task ReadsUniqueCounterpartiesAcrossAllAgreementsWhenConfigured()
    {
        var connection = Environment.GetEnvironmentVariable("SLP_TEST_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:SLP"] = connection }).Build();
        var rows = await new SqlCounterpartyStore(configuration).ReadAsync(CancellationToken.None);
        Assert.NotEmpty(rows);
        Assert.Equal(rows.Count, rows.Select(row => row.Id).Distinct().Count());
        Assert.All(rows, row => {
            Assert.True(row.ContractCount > 0);
            Assert.InRange(row.ActiveContractCount, 0, row.ContractCount);
            Assert.Equal(row.ActiveContractCount, row.ActiveClientContractCount + row.ActivePartnerContractCount);
            Assert.True(row.CustomerContractCount > 0 || row.PerformerContractCount > 0);
            Assert.True(row.ContractCount <= row.CustomerContractCount + row.PerformerContractCount);
            Assert.True(row.ContractCount >= Math.Max(row.CustomerContractCount, row.PerformerContractCount));
        });
    }

    [Fact]
    public async Task ReadsBothContractTypesFromLocalSlpWhenConfigured()
    {
        var connection = Environment.GetEnvironmentVariable("SLP_TEST_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:SLP"] = connection
        }).Build();
        var store = new SqlContractStore(configuration);
        foreach (var type in new[] { "client", "partner" })
        {
            var rows = await store.ReadAsync(type, CancellationToken.None);
            Assert.NotEmpty(rows);
            Assert.All(rows, row => Assert.Equal(type, row.Type));
            Assert.Equal(rows.Count, rows.Select(row => row.Id).Distinct().Count());
        }
    }
}
