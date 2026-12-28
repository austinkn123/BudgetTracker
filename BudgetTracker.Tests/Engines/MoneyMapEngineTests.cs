using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Models;
using BudgetTracker.Domain.Models.MoneyMap;

namespace BudgetTracker.Tests.Engines;

public class MoneyMapEngineTests
{
    private readonly MoneyMapEngine _sut = new();

    private static readonly DateTime Today = new(2026, 10, 30);

    // Category ids: 1 pay, 2 groceries, 3 car insurance, 4 registration, 5 shopping (unplanned), 6 HOA.
    private static readonly Category[] Categories =
    [
        new() { Id = 1, Name = "Net Income", CategoryType = "Income" },
        new() { Id = 2, Name = "Groceries" },
        new() { Id = 3, Name = "Car insurance" },
        new() { Id = 4, Name = "Car registration" },
        new() { Id = 5, Name = "Shopping" },
        new() { Id = 6, Name = "HOA" },
    ];

    private static int _nextId = 1;

    private static Transaction Row(int? categoryId, decimal amount, DateTime on, string type = "Expense", string? payee = null) => new()
    {
        Id = _nextId++,
        CategoryId = categoryId,
        Amount = amount,
        OccurredAt = on,
        TransactionType = type,
        Payee = payee
    };

    private static BudgetPlanEntry Line(int? categoryId, decimal amount, string cadence = "Monthly", string bucket = "Core", string lineType = "Expense", int sort = 0) => new()
    {
        CategoryId = categoryId,
        LineType = lineType,
        Bucket = bucket,
        Cadence = cadence,
        Amount = amount,
        MonthlyEquivalent = cadence == "Annual" ? Math.Round(amount / 12m, 2) : amount,
        SortOrder = sort
    };

    private static BudgetPlan Plan(params BudgetPlanEntry[] entries) => new()
    {
        Name = "Recommended Budget",
        // In effect on Today (2026-10-30): a plan only governs from its own month on.
        PlanMonth = new DateTime(2026, 10, 1),
        IsActive = true,
        NetIncomeMonthly = 6526m,
        Entries = entries
    };

    private MoneyMap Build(BudgetPlan? plan, IReadOnlyList<Transaction> rows, int months = 12, DateTime? historyStart = null) =>
        _sut.Build(plan is null ? [] : [plan], rows, Categories, Today, months, historyStart).Value!;

    [Fact]
    public void Lines_FollowThePlanThenUnplannedSpend_EachAveragedOverTheWindow()
    {
        var plan = Plan(Line(2, 425m, sort: 2), Line(1, 6526m, lineType: "Income", sort: 0), Line(6, 916m, "Annual", sort: 1));
        var rows = new[]
        {
            Row(2, -1200m, new DateTime(2026, 3, 1), payee: "H-E-B"),
            Row(2, -600m, new DateTime(2026, 9, 1), payee: "H Mart"),
            Row(2, 60m, new DateTime(2026, 9, 2), payee: "H-E-B"),      // refund nets against spend
            Row(5, -240m, new DateTime(2026, 6, 1), payee: "Amazon"),   // unplanned
            Row(null, -120m, new DateTime(2026, 6, 1)),                 // uncategorized
            Row(2, -999m, new DateTime(2025, 10, 30)),                  // before the window
            Row(5, -500m, new DateTime(2026, 6, 1), type: "Adjustment") // money moved, not spent
        };

        var map = Build(plan, rows);

        Assert.Equal(new DateTime(2025, 10, 31), map.From);
        Assert.Equal(Today, map.To);
        Assert.Collection(map.Lines,
            hoa => Assert.Equal(("HOA", "Annual", 76.33m, 0m), (hoa.Name, hoa.Cadence, hoa.PlanMonthly, hoa.ActualMonthly)),
            groceries =>
            {
                Assert.Equal(("Groceries", "Core", 425m, 145m), (groceries.Name, groceries.Bucket, groceries.PlanMonthly, groceries.ActualMonthly));
                Assert.Equal(["H-E-B", "H Mart"], groceries.TopPayees);
            },
            shopping => Assert.Equal(("Shopping", null, 0m, 20m), (shopping.Name, shopping.Bucket, shopping.PlanMonthly, shopping.ActualMonthly)),
            uncategorized => Assert.Equal((null, "Uncategorized", 10m), (uncategorized.CategoryId, uncategorized.Name, uncategorized.ActualMonthly)));
    }

    [Fact]
    public void Should_ShowAPlanLineWithNoCategory_AgainstUnsortedSpending()
    {
        // QA M4: the guide saves "Other / not sorted yet" with no category. The map dropped it, so its $90 was in the
        // plan card's total but not in the plan table's or Home's, and unsorted spending read as unplanned.
        var plan = Plan(Line(2, 425m, sort: 0), Line(null, 90m, bucket: "Buffer", sort: 1));
        var rows = new[] { Row(null, -120m, new DateTime(2026, 6, 1), payee: "ATM") };

        var map = Build(plan, rows);

        Assert.Collection(map.Lines,
            groceries => Assert.Equal(("Groceries", 425m), (groceries.Name, groceries.PlanMonthly)),
            other => Assert.Equal(
                (null, "Other / not sorted yet", "Buffer", 90m, 10m),
                (other.CategoryId, other.Name, other.Bucket, other.PlanMonthly, other.ActualMonthly)));
    }

    [Fact]
    public void Should_KeepAPlanLineWithNoCategory_When_NothingIsUnsorted()
    {
        var map = Build(Plan(Line(null, 90m, bucket: "Buffer")), []);

        var other = Assert.Single(map.Lines);
        Assert.Equal((null, 90m, 0m), (other.CategoryId, other.PlanMonthly, other.ActualMonthly));
    }

    [Fact]
    public void UnsortedNet_GoesNegative_WhenPaybacksExceedUnsortedSpend_AndTheLineIsDropped()
    {
        var rows = new[]
        {
            Row(null, -120m, new DateTime(2026, 6, 1), payee: "ATM"),
            Row(null, 600m, new DateTime(2026, 6, 2), payee: "Zelle from Sam"), // a friend paying back dinner
            Row(2, -1200m, new DateTime(2026, 6, 1), payee: "H-E-B")
        };

        var map = Build(null, rows);

        Assert.Equal(-40m, map.UnsortedNetMonthly);
        Assert.DoesNotContain(map.Lines, l => l.CategoryId is null);
    }

    [Fact]
    public void Income_ComesFromTheNewestActivePlan_AndActualsAverageOverTheWindow()
    {
        var older = Plan();
        older.Name = "Baseline";
        older.PlanMonth = new DateTime(2026, 4, 1);
        older.NetIncomeMonthly = 5646m;
        var inactiveNewer = Plan();
        inactiveNewer.Name = "Draft";
        inactiveNewer.PlanMonth = new DateTime(2026, 12, 1);
        inactiveNewer.IsActive = false;
        var current = Plan();

        var map = _sut.Build([older, inactiveNewer, current], [Row(1, 3000m, new DateTime(2026, 10, 2), "Income")], Categories, Today, 3, historyStart: null).Value!;

        Assert.Equal("Recommended Budget", map.PlanName);
        Assert.Equal(6526m, map.PlannedIncomeMonthly);
        Assert.Equal(1000m, map.ActualIncomeMonthly);
        Assert.Equal(new DateTime(2026, 7, 31), map.From);
    }

    [Fact]
    public void NoPlan_StillMapsSpending()
    {
        var map = Build(null, [Row(5, -120m, new DateTime(2026, 10, 1), payee: "Target")]);

        Assert.Null(map.PlanName);
        Assert.Equal(0m, map.PlannedIncomeMonthly);
        Assert.Equal(10m, Assert.Single(map.Lines).ActualMonthly);
        Assert.Empty(map.Upcoming);
    }

    // ── Short history ───────────────────────────────────────────────────────

    [Fact]
    public void ShortHistory_AveragesOverTheWholeMonthsItCovers_NotTheWholeWindow()
    {
        // A bank linked 61 days ago: 2026-08-31 through 2026-10-30 is exactly two whole months back from today.
        var start = new DateTime(2026, 8, 31);
        var rows = new[]
        {
            Row(2, -400m, start, payee: "H-E-B"),
            Row(2, -400m, new DateTime(2026, 10, 1), payee: "H-E-B"),
            Row(1, 6000m, new DateTime(2026, 9, 15), "Income")
        };

        var map = Build(null, rows, historyStart: start);

        Assert.Equal(2m, map.MonthsAveraged);
        Assert.Equal(start, map.From);
        Assert.Equal(400m, Assert.Single(map.Lines).ActualMonthly);
        Assert.Equal(3000m, map.ActualIncomeMonthly);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(28)]
    public void ShortHistory_AMonthlyBillAveragesToItsAmount_WhateverDayItLands(int billDay)
    {
        // QA M2: history from Sep 1, today Dec 10. Dividing by 3.32 months of days counted four Sep-Dec rents over
        // 3.3 months. Only whole months back from today count (Sep 11 to Dec 10), so each bill lands in it once a month.
        var today = new DateTime(2026, 12, 10);
        var rows = Enumerable.Range(9, 4)
            .Select(month => new DateTime(2026, month, billDay))
            .Where(day => day <= today)
            .Select(day => Row(2, -2450m, day, payee: "Rent"))
            .ToList();

        var map = _sut.Build([], rows, Categories, today, 12, historyStart: new DateTime(2026, 9, 1)).Value!;

        Assert.Equal(3m, map.MonthsAveraged);
        Assert.Equal(new DateTime(2026, 9, 11), map.From);
        Assert.Equal(2450m, Assert.Single(map.Lines).ActualMonthly);
    }

    [Fact]
    public void ShortHistory_PayOnThe1stAnd15th_AveragesToTwoPaychecks()
    {
        // QA M2: income read $6,540 a month for $3,100 twice a month.
        var today = new DateTime(2026, 12, 10);
        var rows = new[] { 1, 15 }
            .SelectMany(day => Enumerable.Range(9, 4).Select(month => new DateTime(2026, month, day)))
            .Where(day => day <= today)
            .Select(day => Row(1, 3100m, day, "Income"))
            .ToList();

        var map = _sut.Build([], rows, Categories, today, 12, historyStart: new DateTime(2026, 9, 1)).Value!;

        Assert.Equal(6200m, map.ActualIncomeMonthly);
    }

    [Fact]
    public void ShortHistory_UnderAMonth_IsShownAsOneMonth_NotMultipliedUp()
    {
        var start = Today.AddDays(-6);
        var map = Build(null, [Row(5, -120m, start, payee: "Target")], historyStart: start);

        Assert.Equal(1m, map.MonthsAveraged);
        Assert.Equal(120m, Assert.Single(map.Lines).ActualMonthly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2025-10-31")]
    [InlineData("2024-01-15")]
    public void HistoryFromTheWindowStartOrEarlier_AveragesOverTheWholeWindow(string? historyStart)
    {
        var start = historyStart is null ? (DateTime?)null : DateTime.Parse(historyStart, System.Globalization.CultureInfo.InvariantCulture);
        var map = Build(null, [Row(5, -120m, new DateTime(2026, 10, 1), payee: "Target")], historyStart: start);

        Assert.Equal(12m, map.MonthsAveraged);
        Assert.Equal(10m, Assert.Single(map.Lines).ActualMonthly);
    }

    [Fact]
    public void EarlyInAMonth_TheWindowStillCoversTheFullMonths_SoTheAverageDoesNotDip()
    {
        // Dec 2: a window from Jan 1 held 11 months and 2 days yet divided by 12, so $100 a month read as $91.67.
        var today = new DateTime(2026, 12, 2);
        var rows = Enumerable.Range(0, 12).Select(k => Row(5, -100m, new DateTime(2025, 12, 15).AddMonths(k))).ToList();

        var map = _sut.Build([], rows, Categories, today, 12, historyStart: new DateTime(2024, 1, 1)).Value!;

        Assert.Equal(new DateTime(2025, 12, 3), map.From);
        Assert.Equal(100m, Assert.Single(map.Lines).ActualMonthly);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public void Months_OutsideOneToTwentyFour_IsAFailure(int months)
    {
        Assert.False(_sut.Build([], [], Categories, Today, months, historyStart: null).IsSuccess);
    }

    [Fact]
    public void Bills_PaidTwiceAboutSixMonthsApart_RecurEverySixMonthsAtTheLatestAmount()
    {
        // Switched carriers in October: Clearcover in May, Progressive in October.
        var plan = Plan(Line(3, 1886m, "Annual"));
        var rows = new[]
        {
            Row(3, -1878m, new DateTime(2026, 5, 5), payee: "Clearcover"),
            Row(3, -943m, new DateTime(2026, 10, 8), payee: "Progressive"),
            Row(3, -12m, new DateTime(2026, 7, 1), payee: "Policy fee")   // too small to be the bill itself
        };

        var bills = Build(plan, rows).Upcoming;

        Assert.Equal(
            [(new DateTime(2027, 4, 8), 943m), (new DateTime(2027, 10, 8), 943m)],
            bills.Select(b => (b.Date, b.Amount)));
        Assert.All(bills, b => Assert.Equal(("Car insurance", UpcomingKind.Bill), (b.Label, b.Kind)));
    }

    [Fact]
    public void Bills_PaidOnceOrMonthsApart_EachRecurAYearLater_AndOnlyWhenStillAhead()
    {
        var plan = Plan(Line(4, 283m, "Annual"), Line(6, 916m, "Annual"));
        var rows = new[]
        {
            Row(4, -207m, new DateTime(2025, 11, 15)),
            Row(4, -76m, new DateTime(2026, 9, 14)),
            Row(6, -916m, new DateTime(2026, 1, 13)),
            Row(6, -900m, new DateTime(2025, 10, 1))   // over a year ago: already renewed
        };

        var bills = Build(plan, rows).Upcoming;

        Assert.Equal(
            [(new DateTime(2026, 11, 15), "Car registration", 207m), (new DateTime(2027, 1, 13), "HOA", 916m), (new DateTime(2027, 9, 14), "Car registration", 76m)],
            bills.Select(b => (b.Date, b.Label, b.Amount)));
    }

    [Fact]
    public void Bills_PaidInTwoPartsInOneMonth_RecurAYearLaterInFull()
    {
        var plan = Plan(Line(3, 5300m, "Annual"));
        var rows = new[]
        {
            Row(3, -3200m, new DateTime(2026, 1, 10), payee: "County tax office"),
            Row(3, -2100m, new DateTime(2026, 1, 21), payee: "School district tax")
        };

        var bills = Build(plan, rows).Upcoming;

        Assert.Equal(
            [(new DateTime(2027, 1, 10), 3200m), (new DateTime(2027, 1, 21), 2100m)],
            bills.Select(b => (b.Date, b.Amount)));
    }

    [Fact]
    public void Bills_PaidInTwoPartsEverySixMonths_AreBilledAtBothPartsTogether()
    {
        var plan = Plan(Line(3, 2000m, "Annual"));
        var rows = new[]
        {
            Row(3, -500m, new DateTime(2026, 4, 5)),
            Row(3, -500m, new DateTime(2026, 4, 9)),
            Row(3, -500m, new DateTime(2026, 10, 5)),
            Row(3, -520m, new DateTime(2026, 10, 9))
        };

        var bills = Build(plan, rows).Upcoming;

        Assert.Equal(
            [(new DateTime(2027, 4, 5), 1020m), (new DateTime(2027, 10, 5), 1020m)],
            bills.Select(b => (b.Date, b.Amount)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Bills_AYearlyBillSplitAcrossMonths_IsNotForecastAsAShorterCycle(int monthsApart)
    {
        // Half in one month and half in another is the plan's yearly amount. A cycle that short would cost twice it or more.
        var plan = Plan(Line(3, 5300m, "Annual"));
        var first = new DateTime(2026, 6, 30);
        var second = first.AddMonths(monthsApart);

        var bills = Build(plan, [Row(3, -2650m, first), Row(3, -2650m, second)]).Upcoming;

        Assert.Equal([(first.AddYears(1), 2650m), (second.AddYears(1), 2650m)], bills.Select(b => (b.Date, b.Amount)));
    }

    [Theory]
    [InlineData("Oakwood HOA", "OAKWOOD HOA ")]
    [InlineData(null, "Oakwood HOA")]
    [InlineData(null, null)]
    public void Bills_PaidALittleEarlyThisYear_RecurOnce(string? lastYear, string? thisYear)
    {
        var plan = Plan(Line(6, 916m, "Annual"));
        var rows = new[]
        {
            Row(6, -900m, new DateTime(2025, 11, 5), payee: lastYear),
            Row(6, -950m, new DateTime(2026, 10, 22), payee: thisYear)
        };

        var bills = Build(plan, rows).Upcoming;

        Assert.Equal([(new DateTime(2027, 10, 22), 950m)], bills.Select(b => (b.Date, b.Amount)));
    }

    [Fact]
    public void Bills_ToTwoPayeesAlmostAYearApart_BothRecur()
    {
        var plan = Plan(Line(4, 160m, "Annual"));
        var rows = new[]
        {
            Row(4, -80m, new DateTime(2025, 11, 5), payee: "County clerk"),
            Row(4, -80m, new DateTime(2026, 10, 22), payee: "State inspection")
        };

        var bills = Build(plan, rows).Upcoming;

        Assert.Equal([new DateTime(2026, 11, 5), new DateTime(2027, 10, 22)], bills.Select(b => b.Date));
    }

    [Fact]
    public void ExtraPaychecks_AreTheMonthsAheadWithAThirdBiweeklyPayday()
    {
        var plan = Plan(Line(1, 6526m, lineType: "Income"));
        var rows = new[]
        {
            Row(1, 3043.63m, new DateTime(2026, 9, 18), "Income"),
            Row(1, 3043.63m, new DateTime(2026, 10, 2), "Income"),
            Row(1, 3043.62m, new DateTime(2026, 10, 16), "Income"),
            Row(1, 166m, new DateTime(2026, 10, 20), "Income"),       // a tax refund between paychecks
            Row(1, 3262.80m, new DateTime(2026, 10, 30), "Income")    // includes a one-off travel reimbursement
        };

        var extras = Build(plan, rows).Upcoming;

        // October 2026 already had its third (Oct 2, 16, 30), so the next are April and October 2027, at the usual
        // paycheck rather than the latest one's one-off bump.
        Assert.Equal(
            [(new DateTime(2027, 4, 30), 3043.63m), (new DateTime(2027, 10, 29), 3043.63m)],
            extras.Select(e => (e.Date, e.Amount)));
        Assert.All(extras, e => Assert.Equal(UpcomingKind.ExtraPaycheck, e.Kind));
    }

    [Fact]
    public void ExtraPaychecks_NoneForMonthlyPay()
    {
        var plan = Plan(Line(1, 6526m, lineType: "Income"));
        var rows = new[] { Row(1, 6526m, new DateTime(2026, 9, 30), "Income"), Row(1, 6526m, new DateTime(2026, 10, 30), "Income") };

        Assert.Empty(Build(plan, rows).Upcoming);
    }

    // ── DescribeHistory / PaycheckFloor ─────────────────────────────────────

    [Theory]
    [InlineData(12, 2025, 10, 30)]   // bills look back a year, which reaches past a 12-month window's first day
    [InlineData(1, 2025, 10, 30)]
    [InlineData(24, 2024, 10, 31)]   // a 24-month window reaches further than the bill lookback
    public void DescribeHistory_FromIsTheEarlierOfTheWindowStartAndTheBillLookback(int months, int year, int month, int day)
    {
        var history = _sut.DescribeHistory([], Today, months);

        Assert.True(history.IsSuccess);
        Assert.Equal(new DateTime(year, month, day), history.Value!.From);
    }

    [Fact]
    public void DescribeHistory_PayCategoriesAreTheNewestActivePlansIncomeLines()
    {
        var stale = Plan(Line(9, 100m, lineType: "Income"));
        stale.PlanMonth = new DateTime(2026, 1, 1);
        var inactive = Plan(Line(8, 100m, lineType: "Income"));
        inactive.PlanMonth = new DateTime(2027, 1, 1);
        inactive.IsActive = false;
        var current = Plan(Line(1, 6526m, lineType: "Income"), Line(7, 50m, lineType: "Income"), Line(2, 425m));

        var history = _sut.DescribeHistory([stale, inactive, current], Today, 12).Value!;

        Assert.Equal([1, 7], history.PayCategoryIds.Order());
        Assert.Equal(6, history.RecentPaychecks);
    }

    [Fact]
    public void Build_IgnoresAnActivePlanDatedAfterToday_LikeTheDashboard()
    {
        // A plan made ahead for next month must not take over this month's map (BudgetPlanEngine.SelectEffectivePlan).
        var current = Plan();
        var nextMonth = Plan(Line(2, 999m));
        nextMonth.Name = "December";
        nextMonth.PlanMonth = new DateTime(Today.Year, Today.Month, 1).AddMonths(1);
        nextMonth.NetIncomeMonthly = 1m;

        var map = _sut.Build([current, nextMonth], [], Categories, Today, 3, historyStart: null).Value!;

        Assert.Equal("Recommended Budget", map.PlanName);
        Assert.Equal(6526m, map.PlannedIncomeMonthly);
    }

    [Fact]
    public void Build_UsesAPlanDatedThisMonth_EvenOnTheFirst()
    {
        var thisMonth = Plan();
        thisMonth.PlanMonth = new DateTime(Today.Year, Today.Month, 1);

        var map = _sut.Build([thisMonth], [], Categories, new DateTime(Today.Year, Today.Month, 1), 3, historyStart: null).Value!;

        Assert.Equal("Recommended Budget", map.PlanName);
    }

    [Fact]
    public void Build_WithOnlyAFuturePlan_HasNoPlan()
    {
        var future = Plan();
        future.PlanMonth = new DateTime(Today.Year, Today.Month, 1).AddMonths(2);

        var map = _sut.Build([future], [], Categories, Today, 3, historyStart: null).Value!;

        Assert.Null(map.PlanName);
        Assert.Empty(map.Upcoming);
    }

    [Fact]
    public void DescribeHistory_IgnoresAnActivePlanDatedAfterToday()
    {
        var current = Plan(Line(1, 6526m, lineType: "Income"));
        var nextMonth = Plan(Line(8, 100m, lineType: "Income"));
        nextMonth.PlanMonth = new DateTime(Today.Year, Today.Month, 1).AddMonths(1);

        var history = _sut.DescribeHistory([current, nextMonth], Today, 12).Value!;

        Assert.Equal([1], history.PayCategoryIds);
    }

    [Fact]
    public void DescribeHistory_NoPlan_HasNoPayCategories()
    {
        Assert.Empty(_sut.DescribeHistory([], Today, 12).Value!.PayCategoryIds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public void DescribeHistory_MonthsOutOfRange_IsAFailure(int months)
    {
        var history = _sut.DescribeHistory([], Today, months);

        Assert.False(history.IsSuccess);
        Assert.Equal("months must be between 1 and 24", history.Error);
    }

    [Theory]
    [InlineData(2000, 1000)]
    [InlineData(-300, -150)]
    [InlineData(0.01, 0.005)]
    public void PaycheckFloor_IsHalfTheLatestPay(decimal latest, decimal expected) =>
        Assert.Equal(expected, _sut.PaycheckFloor(latest));
}
