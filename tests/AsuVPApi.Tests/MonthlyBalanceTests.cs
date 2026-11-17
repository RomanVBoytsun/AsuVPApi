using AsuVPApi.Sample.Contracts;
using Xunit;
namespace AsuVPApi.Tests;
public class MonthlyBalanceTests
{
    [Fact]
    public void MultipleAgreementsUseEarliestKnownStartDate()
    {
        BalanceContract[] contracts=[new(Guid.NewGuid(),"AGREEMENT-TEO",new(2026,10,15)),new(Guid.NewGuid(),"AGREEMENT-TEO"),new(Guid.NewGuid(),"AGREEMENT-TEO",new(2026,9,25))];
        var start=MonthlyBalanceSeries.StartDate(contracts);
        Assert.Equal(new DateOnly(2026,9,25),start);
        Assert.Equal(new DateOnly(2026,9,1),MonthlyBalanceSeries.Calculate(new(2026,11,17),[],start)[0].Date);
        Assert.Null(MonthlyBalanceSeries.StartDate([new(Guid.NewGuid(),"AGREEMENT-TEO")]));
    }
    [Fact]
    public void StartsAtFirstDayOfAgreementStartMonth()
    {
        var values=MonthlyBalanceSeries.Calculate(new(2026,11,17),[(new(2026,8,1),100m)],new(2026,9,25));
        Assert.Equal(3,values.Count);Assert.Equal(new DateOnly(2026,9,1),values[0].Date);
        Assert.Equal(100m,values[0].Balance);Assert.Equal(new DateOnly(2026,11,1),values[^1].Date);
    }
    [Fact]
    public void CurrentMonthAgreementHasOnePointAndFutureAgreementHasNone()
    {
        var values=MonthlyBalanceSeries.Calculate(new(2026,11,17),[],new(2026,11,17));
        Assert.Equal(new DateOnly(2026,11,1),Assert.Single(values).Date);
        Assert.Empty(MonthlyBalanceSeries.Calculate(new(2026,11,17),[],new(2026,12,1)));
        Assert.Equal(12,MonthlyBalanceSeries.Calculate(new(2026,11,17),[],new(2020,1,1)).Count);
    }
    [Fact]
    public void IncludesCurrentMonthAndElevenPreviousAcrossYearBoundary()
    {
        var dates=MonthlyBalanceSeries.Periods(new(2026,11,17));
        Assert.Equal(12,dates.Count);Assert.Equal(new DateOnly(2025,12,1),dates[0]);Assert.Equal(new DateOnly(2026,11,1),dates[^1]);
        Assert.All(dates,date=>Assert.Equal(1,date.Day));
    }
    [Fact]
    public void IncludesOldHistoryAndExcludesOperationsInTheBoundaryMonth()
    {
        var values=MonthlyBalanceSeries.Calculate(new(2026,11,17),[(new(2020,1,1),100m),(new(2025,12,1),-150m),(new(2026,10,1),25m),(new(2026,11,1),10000m)]);
        Assert.Equal(100m,values[0].Balance);Assert.Equal(-50m,values[1].Balance);Assert.Equal(-25m,values[^1].Balance);
    }
    [Fact]
    public void EmptyHistoryReturnsTwelveZeroes()
    {
        var values=MonthlyBalanceSeries.Calculate(new(2026,1,31),[]);
        Assert.Equal(12,values.Count);Assert.All(values,value=>Assert.Equal(0m,value.Balance));
        Assert.Equal(new DateOnly(2025,2,1),values[0].Date);
    }
}
