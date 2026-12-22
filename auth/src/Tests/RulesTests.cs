using Lab.Approvals;

namespace Lab.Tests;

/// Rules.MayApprove is pure: who is asking, the payment, the caller's limit and whether Keycloak says they are an
/// approver now. One test per reason, in the order the rules check them, then the one that is allowed.
public class RulesTests
{
    private const string Sam = "ffa9fbec-0a71-4336-8f05-a0ddeb5b03c1";
    private const string Priya = "decc30ae-6eb3-46ae-8d1b-6ab42315fd8a";
    private const string Ana = "5415fe60-f8c1-4cde-95a1-e406c6073aff";

    private static readonly Caller SamTheCreator = new(Sam, "acme", ["creator"]);
    private static readonly Caller PriyaTheApprover = new(Priya, "acme", ["approver"]);
    private static readonly Caller AnaAtGlobex = new(Ana, "globex", ["approver"]);

    private static Payment AcmePayment(string createdBy = Sam, decimal amount = 5000) =>
        new(Guid.NewGuid(), "acme", createdBy, amount);

    [Fact]
    public void Not_an_approver_in_the_token()
    {
        var d = Rules.MayApprove(SamTheCreator, AcmePayment(createdBy: Priya), limit: 10000, approverNow: true);
        Assert.Equal(new Decision(false, "not an approver (token)"), d);
    }

    [Fact]
    public void Payment_of_another_company()
    {
        var d = Rules.MayApprove(AnaAtGlobex, AcmePayment(), limit: 10000, approverNow: true);
        Assert.Equal(new Decision(false, "payment belongs to another company"), d);
    }

    [Fact]
    public void Four_eyes_the_creator_may_not_approve()
    {
        var d = Rules.MayApprove(PriyaTheApprover, AcmePayment(createdBy: Priya), limit: 10000, approverNow: true);
        Assert.Equal(new Decision(false, "four eyes: you created it"), d);
    }

    [Fact]
    public void Over_the_limit()
    {
        var d = Rules.MayApprove(PriyaTheApprover, AcmePayment(amount: 20000), limit: 10000, approverNow: true);
        Assert.Equal(new Decision(false, "over your approval limit"), d);
    }

    [Fact]
    public void No_limit_at_all_is_over_it()
    {
        var d = Rules.MayApprove(PriyaTheApprover, AcmePayment(), limit: null, approverNow: true);
        Assert.Equal(new Decision(false, "over your approval limit"), d);
    }

    [Fact]
    public void No_longer_an_approver_now()
    {
        var d = Rules.MayApprove(PriyaTheApprover, AcmePayment(), limit: 10000, approverNow: false);
        Assert.Equal(new Decision(false, "no longer an approver (checked now)"), d);
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(10000)] // the limit itself is within it
    public void Priya_may_approve_what_sam_created(decimal amount)
    {
        var d = Rules.MayApprove(PriyaTheApprover, AcmePayment(amount: amount), limit: 10000, approverNow: true);
        Assert.True(d.Allowed, d.Reason);
    }

    [Fact]
    public void The_first_failing_check_wins()
    {
        // Ana approving acme's payment that she created, over her limit, and no longer an approver: four checks
        // fail, and the company is the first of them.
        var d = Rules.MayApprove(AnaAtGlobex, AcmePayment(createdBy: Ana, amount: 50000), limit: 10000,
            approverNow: false);
        Assert.Equal(new Decision(false, "payment belongs to another company"), d);
    }
}
