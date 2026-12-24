using System.Globalization;
using LightningEnable.Mcp.Models;

namespace LightningEnable.Mcp.Services;

/// <summary>
/// Wording shared by every paying tool when a payment needs a confirmation code. The budget
/// service decides WHY a code is needed (<see cref="ApprovalCheckResult.ConfirmationReason"/>);
/// the tools only word it. Mirrors the Python <c>confirmation_text</c>; keep the two identical.
/// </summary>
public static class ConfirmationText
{
    public const string FirstPayment = "first_payment";
    public const string AboveThreshold = "above_threshold";

    public const string FirstPaymentClause =
        "is the first payment of this session, which always needs confirmation " +
        "(session.requireApprovalForFirstPayment)";

    public const string AboveThresholdClause = "is above the auto-approve threshold";

    /// <summary><c>first_payment</c> or <c>above_threshold</c> (the default when the budget gave none).</summary>
    public static string Reason(ApprovalCheckResult approval) =>
        approval.ConfirmationReason == FirstPayment ? FirstPayment : AboveThreshold;

    /// <summary>A dollar figure for a confirmation message: never "$0.00" for a payment under a cent.</summary>
    public static string UsdText(decimal amountUsd) =>
        amountUsd < 0.01m ? "under $0.01" : "$" + amountUsd.ToString("N2", CultureInfo.InvariantCulture);

    /// <summary><c>up to $5.00</c>, or <c>under $0.01</c> (never "up to under ...").</summary>
    public static string UpToUsdText(decimal amountUsd) =>
        amountUsd < 0.01m ? UsdText(amountUsd) : "up to " + UsdText(amountUsd);

    /// <summary>The predicate naming why: "is the first payment of this session, ..." or "is above the auto-approve threshold".</summary>
    public static string ReasonClause(string reason) =>
        reason == FirstPayment ? FirstPaymentClause : AboveThresholdClause;

    /// <summary>The suffix for the operator's console line.</summary>
    public static string ConsoleReason(string reason) =>
        reason == FirstPayment
            ? "first payment of this session, which always needs confirmation (session.requireApprovalForFirstPayment)"
            : "above the auto-approve threshold";
}
