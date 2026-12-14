using System.ComponentModel.DataAnnotations;

namespace LosLms.Models;

/// <summary>
/// Something an officer needs an Admin to decide: bypass a gate, or reject an application.
/// </summary>
/// <remarks>
/// One table for all three request types rather than three. They differ only in what approving them
/// does — everything else (who asked, when, why, who decided, what they said) is identical, and three
/// near-identical tables would mean the Admin Inbox joined across all of them to build one list.
///
/// No CompanyId of its own. A request reaches its company through its application, which is already
/// query-filtered, so the Inbox is tenant-scoped without a second filter that could disagree with the
/// first.
/// </remarks>
public class AdminRequest
{
    public int Id { get; set; }

    [MaxLength(20)]
    public string ApplicationId { get; set; } = string.Empty;

    /// <summary>One of <see cref="CibilBypass"/>, <see cref="MakeModelCapBypass"/>, <see cref="Reject"/>.</summary>
    [MaxLength(30)]
    public string RequestType { get; set; } = string.Empty;

    /// <summary>Pending / Approved / Denied.</summary>
    [MaxLength(20)]
    public string Status { get; set; } = Pending;

    public string? RequestedByUserId { get; set; }

    public DateTime RequestedAt { get; set; }

    /// <summary>Required when rejecting; optional context on the two bypass types.</summary>
    [MaxLength(1000)]
    public string? RequestReason { get; set; }

    /// <summary>
    /// What the request is about, when "this application" is not specific enough. A vehicle cap
    /// bypass names the exact make/model/year, so approving one does not quietly clear a different
    /// vehicle swapped in afterwards. Null for types where the application itself is the subject.
    /// </summary>
    [MaxLength(120)]
    public string? SubjectKey { get; set; }

    public string? ReviewedByUserId { get; set; }

    public DateTime? ReviewedAt { get; set; }

    /// <summary>
    /// The Admin's words. Required when denying — "no" without a reason is not a decision an officer
    /// can act on — and optional when approving.
    /// </summary>
    [MaxLength(1000)]
    public string? ReviewNote { get; set; }

    public Application? Application { get; set; }
    public ApplicationUser? RequestedBy { get; set; }
    public ApplicationUser? ReviewedBy { get; set; }

    // ---- Request types ----

    /// <summary>Unblocks the CIBIL gate for the whole application.</summary>
    public const string CibilBypass = "CibilBypass";

    /// <summary>Unblocks Customer Details when Digio KYC checks are missing; scoped to the exact set of gaps (the subject key).</summary>
    public const string KycBypass = "KycBypass";

    /// <summary>Unblocks Loan &amp; Security when the vehicle is over cap or absent from the catalog.</summary>
    public const string MakeModelCapBypass = "MakeModelCapBypass";

    /// <summary>
    /// Approving this changes a catalog vehicle's cap to a new ceiling. The new amount rides in the
    /// <see cref="SubjectKey"/> — "Make Model|Year|NewAmount" — so approval needs nothing typed.
    /// </summary>
    public const string MakeModelCapChange = "MakeModelCapChange";

    /// <summary>Approving this is what actually rejects the application.</summary>
    public const string Reject = "Reject";

    /// <summary>
    /// An officer's request for an Admin to sanction the loan. Approving it IS the sanction: it records
    /// the approving Admin as the approver, the initiating officer as the recommender, and moves the
    /// application to Sanctioned. This is what stops a file at Approvals until an Admin has decided it.
    /// </summary>
    public const string SanctionApproval = "SanctionApproval";

    /// <summary>Lets funds be released although the Digio agreement-signed / mandate-registered gate is not met.</summary>
    public const string DigioReleaseBypass = "DigioReleaseBypass";

    /// <summary>
    /// An officer's RCU findings submitted for an Admin to decide. Approving it only acknowledges the submission: the Admin sets the
    /// outcome (Recommended / Not recommended) on the Reports (RCU) screen, which staff cannot do.
    /// </summary>
    public const string RcuReview = "RcuReview";

    /// <summary>
    /// An officer's payment details submitted for an Admin to approve before any money is paid. Approving it freezes the amount and
    /// payee (see Services/Disbursal/DisbursementWorkflow.cs); denying it sends the payout back to Draft.
    /// </summary>
    public const string DisbursementApproval = "DisbursementApproval";

    /// <summary>
    /// Raised automatically when Stages 1 and 2 are complete. The application stays at Stage 2 until an Admin approves it; only then does it
    /// reach Verification, and until then no Digio call is made for it (<see cref="DigioClient"/> enforces that).
    /// </summary>
    public const string ProceedApproval = "ProceedApproval";

    /// <summary>
    /// Debit one EMI early, or only part of it this once (Services/Servicing/CollectEarly.cs). Decided on the loan page, because approving
    /// it creates the debit.
    /// </summary>
    public const string EarlyCollection = "EarlyCollection";

    /// <summary>Move one unpaid EMI's due date (Services/Servicing/DueDateMove.cs). Decided on the loan page.</summary>
    public const string DueDateMove = "DueDateMove";

    /// <summary>
    /// A partner app's list of new EMI dates (Services/PartnerApi/PartnerDateChanges.cs). Decided on the loan page, all or nothing;
    /// with the company setting on it is stored already Approved. No requester: the list is in <see cref="PartnerDateChange"/>.
    /// </summary>
    public const string PartnerDueDates = "PartnerDueDates";

    /// <summary>
    /// Staff ask an Admin to allow ONE re-check of a verification that is already on file (Services/Digio/VerificationLock.cs). Subject key =
    /// "SUBJECT|partyId". Approving it IS the Allow re-check grant; it is decided where that button is, on the stage page.
    /// </summary>
    public const string RecheckRequest = "RecheckRequest";

    /// <summary>Raised and decided on the loan page, never on a stage page.</summary>
    public static readonly string[] LoanPageTypes = { EarlyCollection, DueDateMove, PartnerDueDates };

    // ---- Statuses ----

    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Denied = "Denied";

    /// <summary>Taken back by the requester (or cancelled by an Admin) before it was decided.</summary>
    public const string Withdrawn = "Withdrawn";

    /// <summary>Human label for the Inbox, so the raw enum value never reaches a screen.</summary>
    public static string LabelFor(string requestType) => requestType switch
    {
        CibilBypass => "CIBIL bypass",
        KycBypass => "KYC bypass",
        MakeModelCapBypass => "Vehicle cap bypass",
        MakeModelCapChange => "Vehicle cap change",
        Reject => "Reject application",
        SanctionApproval => "Sanction approval",
        DigioReleaseBypass => "Release without signed agreement / mandate",
        EarlyCollection => "Early / part collection",
        DueDateMove => "Move EMI due date",
        PartnerDueDates => "Move EMI dates (partner app)",
        RecheckRequest => "Re-check a verification",
        RcuReview => "RCU outcome for review",
        DisbursementApproval => "Payment approval (disbursement)",
        ProceedApproval => "Approval to proceed to Verification",
        _ => requestType,
    };
}
