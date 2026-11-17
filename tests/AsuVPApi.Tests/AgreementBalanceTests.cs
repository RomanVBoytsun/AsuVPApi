using AsuVPApi.Sample.Contracts;
using Xunit;

namespace AsuVPApi.Tests;

public class AgreementBalanceTests
{
    private static readonly Guid Id=Guid.NewGuid();
    private static readonly DateOnly Today=new(2026,11,17);
    private static AgreementBalanceEvent Event(int day,string code,decimal amount)=>new(new(2026,11,day),code,amount);

    [Fact]
    public void CountsAllOperationTypesAndIgnoresFuture()
    {
        var result=AgreementBalanceCalculator.Calculate(Id,Today,[
            new(new(2026,10,1),"Payment",100),Event(1,"ActCompletionWork",-300),
            Event(2,"Payment",150),Event(3,"FineToClient",-10),Event(4,"CommercialRoute_Setting",-80),
            Event(5,"InvoicedWork",30),Event(18,"Payment",10000)]);
        Assert.Equal(-110m,result.Balance);
        Assert.Equal(new DateOnly(2026,11,1),result.DebtSince);
        Assert.Equal(310m,result.Accrued); Assert.Equal(150m,result.Paid);
    }
    [Fact]
    public void UsesLatestUnpaidDebtAfterZeroAndPositiveRepayments()
    {
        var result=AgreementBalanceCalculator.Calculate(Id,Today,[Event(1,"ActCompletionWork",-100),Event(2,"Payment",100),
            Event(3,"CommercialRoute_Setting",-50),Event(4,"InvoicedWork",60),Event(6,"FineToClient",-25)]);
        Assert.Equal(-15m,result.Balance);Assert.Equal(new DateOnly(2026,11,6),result.DebtSince);
    }
    [Fact]
    public void GroupsSameDayOperationsBeforeDeterminingDebtAndAcceptsUnsortedHistory()
    {
        var result=AgreementBalanceCalculator.Calculate(Id,Today,[Event(4,"FineToClient",-5),Event(2,"Payment",100),Event(2,"ActCompletionWork",-100)]);
        Assert.Equal(new DateOnly(2026,11,4),result.DebtSince);
    }
    [Theory]
    [InlineData(100)] [InlineData(150)]
    public void NonnegativeBalanceHasNoDebtDate(int payment)
    {
        var result=AgreementBalanceCalculator.Calculate(Id,Today,[Event(1,"ActCompletionWork",-100),Event(17,"Payment",payment)]);
        Assert.True(result.Balance>=0);Assert.Null(result.DebtSince);
    }
    [Fact]
    public void LinkedAgreementWithoutOperationsHasZeroBalance()
    {
        var result=AgreementBalanceCalculator.Calculate(Id,Today,[]);
        Assert.Equal(0m,result.Balance);Assert.Null(result.DebtSince);
    }
}
