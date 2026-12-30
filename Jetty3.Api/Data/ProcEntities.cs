using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Jetty3.Api.Data;

// Procedures: approved operating documents (start-up, commissioning, normal operating, emergency response…) and their runs.
// Kept in their own collections, not in the workspace document. Times are the server's (UTC).
// Step refs contain dots ("4.3.5"), so per-step data is kept in lists with a Ref field, never as document keys.

public class ProcPersonDoc
{
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("pos"), BsonIgnoreIfDefault] public string Pos { get; set; } = "";
    /// <summary>on a run's crew without an app account (no email; 30 Dec): the shift lead signs their steps for them</summary>
    [BsonElement("guest"), BsonIgnoreIfDefault] public bool Guest { get; set; }
    [BsonElement("co"), BsonIgnoreIfDefault] public string Company { get; set; } = "";
    [BsonElement("phone"), BsonIgnoreIfDefault] public string Phone { get; set; } = "";
}

/// <summary>someone in one of the procedure's extra crew roles (Electrician, Instrument technician...) for a run: on the record only</summary>
public class ProcExtraDoc
{
    [BsonElement("role")] public string Role { get; set; } = "";
    [BsonElement("p")] public ProcPersonDoc Person { get; set; } = new();
}

public class ProcReadingDoc
{
    [BsonElement("label")] public string Label { get; set; } = "";
    [BsonElement("unit")] public string Unit { get; set; } = "";
    [BsonElement("min")] public double Min { get; set; }
    [BsonElement("max")] public double Max { get; set; }
    /// <summary>a draft whose lowest (or highest) limit isn't set yet; Min (or Max) is then not a limit</summary>
    [BsonElement("noMin"), BsonIgnoreIfDefault] public bool NoMin { get; set; }
    [BsonElement("noMax"), BsonIgnoreIfDefault] public bool NoMax { get; set; }
}

/// <summary>A warning (risk to people), caution (risk to equipment) or note above a step. Span: the steps it covers.</summary>
public class ProcNoteDoc
{
    [BsonElement("k")] public string K { get; set; } = "note";
    [BsonElement("t")] public string T { get; set; } = "";
    [BsonElement("span"), BsonIgnoreIfDefault] public int Span { get; set; }
    /// <summary>Stable id, so review can track an edit or a deletion of this note (brief 9.4ai). Older notes have none.</summary>
    [BsonElement("id"), BsonIgnoreIfNull] public string? Id { get; set; }
    /// <summary>a section note that also applies to later sections (their ids), e.g. a caution "from Section E to Section H" (9.4aq)</summary>
    [BsonElement("covers"), BsonIgnoreIfNull] public List<string>? Covers { get; set; }
}

public class ProcPicDoc
{
    [BsonElement("file")] public DryFile File { get; set; } = new();
    [BsonElement("cap"), BsonIgnoreIfDefault] public string Cap { get; set; } = "";
}

/// <summary>One step as written in the procedure. Role = panel | field | super.</summary>
public class ProcStepDoc
{
    [BsonElement("ref")] public string Ref { get; set; } = "";
    [BsonElement("section")] public string Section { get; set; } = "";
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("role")] public string Role { get; set; } = "panel";
    [BsonElement("caution"), BsonIgnoreIfDefault] public string Caution { get; set; } = "";
    [BsonElement("reading"), BsonIgnoreIfNull] public ProcReadingDoc? Reading { get; set; }
    [BsonElement("photo")] public bool Photo { get; set; }
    [BsonElement("note")] public bool Note { get; set; }
    /// <summary>independent check after sign-off</summary>
    [BsonElement("verify")] public bool Verify { get; set; }
    [BsonElement("holdPoint")] public bool HoldPoint { get; set; }
    /// <summary>no prerequisite</summary>
    [BsonElement("free")] public bool Free { get; set; }
    /// <summary>prerequisite is this step instead of the one above</summary>
    [BsonElement("after"), BsonIgnoreIfDefault] public string After { get; set; } = "";
    [BsonElement("pid")] public bool Pid { get; set; }
    /// <summary>import: what the app wasn't sure of ("the app wasn't sure who does 4.2.1"); cleared when the author marks it checked</summary>
    [BsonElement("flag"), BsonIgnoreIfDefault] public string Flag { get; set; } = "";
    /// <summary>the import flag the author marked checked (kept so Mark as Checked can be undone; never shown in a run)</summary>
    [BsonElement("checked"), BsonIgnoreIfDefault] public string Checked { get; set; } = "";

    // ---- written in the editor (build step j) ----
    /// <summary>stays the same when the step moves; Ref is worked out from its place</summary>
    [BsonElement("id"), BsonIgnoreIfDefault] public string Id { get; set; } = "";
    /// <summary>action parties in order panel, field, super; Role is the first</summary>
    [BsonElement("roles"), BsonIgnoreIfNull] public List<string>? Roles { get; set; }
    /// <summary>the name typed for "Others" (super), as typed</summary>
    [BsonElement("other"), BsonIgnoreIfDefault] public string Other { get; set; } = "";
    [BsonElement("info"), BsonIgnoreIfDefault] public string Info { get; set; } = "";
    [BsonElement("notes"), BsonIgnoreIfNull] public List<ProcNoteDoc>? Notes { get; set; }
    /// <summary>rows of cells; the first row is the header</summary>
    [BsonElement("table"), BsonIgnoreIfNull] public List<List<string>>? Table { get; set; }
    [BsonElement("pics"), BsonIgnoreIfNull] public List<ProcPicDoc>? Pics { get; set; }
    [BsonElement("files"), BsonIgnoreIfNull] public List<DryFile>? Files { get; set; }
    [BsonElement("links"), BsonIgnoreIfNull] public List<string>? Links { get; set; }
    /// <summary>the saved step it was made from (brief 9.4: "Saved step · name"); "" = a step of its own</summary>
    [BsonElement("saved"), BsonIgnoreIfDefault] public string Saved { get; set; } = "";
    [BsonElement("savedName"), BsonIgnoreIfDefault] public string SavedName { get; set; } = "";

    // ---- kept from an imported document (brief 9.4av, 9.4az) ----
    /// <summary>the document's own number ("A.1.3"), shown in place of the worked-out one; Ref stays the decimal key runs use</summary>
    [BsonElement("no"), BsonIgnoreIfDefault] public string No { get; set; } = "";
    /// <summary>headings the document has just above this step ("3.1.3 Manual Valves"), as written, one per line</summary>
    [BsonElement("head"), BsonIgnoreIfDefault] public string Head { get; set; } = "";
    /// <summary>a line-up check: the items checked one by one when the procedure runs</summary>
    [BsonElement("lineup"), BsonIgnoreIfNull] public ProcLineupDoc? Lineup { get; set; }
}

/// <summary>A line-up check (9.4az). Kind: Manual valves, Control valves, Spades and blinds, Relief valves, Other.</summary>
public class ProcLineupDoc
{
    [BsonElement("kind")] public string Kind { get; set; } = "Other";
    [BsonElement("rows")] public List<ProcLineupRowDoc> Rows { get; set; } = new();
}

/// <summary>One item: its own number (A.0.18, or the step's number and a letter), tag, description, PEFS drawing and the required position or setting</summary>
public class ProcLineupRowDoc
{
    [BsonElement("n"), BsonIgnoreIfDefault] public string N { get; set; } = "";
    [BsonElement("tag"), BsonIgnoreIfDefault] public string Tag { get; set; } = "";
    [BsonElement("desc"), BsonIgnoreIfDefault] public string Desc { get; set; } = "";
    [BsonElement("pefs"), BsonIgnoreIfDefault] public string Pefs { get; set; } = "";
    [BsonElement("req"), BsonIgnoreIfDefault] public string Req { get; set; } = "";
}

public class ProcSectionDoc
{
    [BsonElement("key")] public string Key { get; set; } = "";
    [BsonElement("title")] public string Title { get; set; } = "";
    /// <summary>editor: stays the same when the section moves</summary>
    [BsonElement("id"), BsonIgnoreIfDefault] public string Id { get; set; } = "";
    /// <summary>the chapter its number starts with ("4" in 4.2); "" numbers sections 1, 2, 3</summary>
    [BsonElement("ch"), BsonIgnoreIfNull] public string? Ch { get; set; }
    /// <summary>initial and intermediate (final for the last section) steady conditions, one line each</summary>
    [BsonElement("init"), BsonIgnoreIfNull] public List<string>? Init { get; set; }
    [BsonElement("fin"), BsonIgnoreIfNull] public List<string>? Fin { get; set; }
    /// <summary>the document's own wording of the boxes: "Initial", "Intermediate" or "Final" (9.4aq); empty = the house wording</summary>
    [BsonElement("initLabel"), BsonIgnoreIfDefault] public string InitLabel { get; set; } = "";
    [BsonElement("finLabel"), BsonIgnoreIfDefault] public string FinLabel { get; set; } = "";
    /// <summary>notes, cautions and warnings for the whole section, shown above its steps (9.4aq)</summary>
    [BsonElement("notes"), BsonIgnoreIfNull] public List<ProcNoteDoc>? Notes { get; set; }
    /// <summary>the document's own number ("A.1"), shown in place of the worked-out one</summary>
    [BsonElement("no"), BsonIgnoreIfDefault] public string No { get; set; } = "";
}

public class ProcHazardDoc
{
    [BsonElement("title")] public string Title { get; set; } = "";
    [BsonElement("text")] public string Text { get; set; } = "";
}

public class ProcReferenceDoc
{
    [BsonElement("kind")] public string Kind { get; set; } = "";
    [BsonElement("text")] public string Text { get; set; } = "";
}

/// <summary>"1–3 Overview": headings follow the company's procedure standard. Plain text.</summary>
public class ProcOverviewDoc
{
    /// <summary>Description and Summary</summary>
    [BsonElement("summary"), BsonIgnoreIfDefault] public string Summary { get; set; } = "";
    [BsonElement("purpose")] public List<string> Purpose { get; set; } = new();
    [BsonElement("prerequisites")] public List<string> Prerequisites { get; set; } = new();
    [BsonElement("start")] public string Start { get; set; } = "";
    [BsonElement("end")] public string End { get; set; } = "";
    [BsonElement("hazards")] public List<ProcHazardDoc> Hazards { get; set; } = new();
    [BsonElement("ppe")] public string Ppe { get; set; } = "";
    [BsonElement("references")] public List<ProcReferenceDoc> References { get; set; } = new();
    /// <summary>an imported document's numbered front parts ("4 Initial Start-up"), kept as the document has them</summary>
    [BsonElement("parts"), BsonIgnoreIfNull] public List<ProcPartDoc>? Parts { get; set; }
    /// <summary>an imported document's appendices: drawings (files), registers (tables), logs</summary>
    [BsonElement("apps"), BsonIgnoreIfNull] public List<ProcAppDoc>? Apps { get; set; }
    /// <summary>crew roles beyond Shift Lead, Panel and Field (30 Dec): filled at Start Run, on the record only (no steps of their own)</summary>
    [BsonElement("crewRoles"), BsonIgnoreIfNull] public List<string>? CrewRoles { get; set; }
}

/// <summary>a block of an imported front part or appendix: t is p, h, li, table, pic or file</summary>
public class ProcBlockDoc
{
    [BsonElement("t")] public string T { get; set; } = "p";
    [BsonElement("text"), BsonIgnoreIfDefault] public string Text { get; set; } = "";
    [BsonElement("head"), BsonIgnoreIfNull] public List<string>? Head { get; set; }
    [BsonElement("rows"), BsonIgnoreIfNull] public List<List<string>>? Rows { get; set; }
    [BsonElement("file"), BsonIgnoreIfNull] public DryFile? File { get; set; }
    [BsonElement("cap"), BsonIgnoreIfDefault] public string Cap { get; set; } = "";
    /// <summary>a bullet's level: 0 a bullet, 1 a sub-bullet, 2 under that</summary>
    [BsonElement("lv"), BsonIgnoreIfDefault] public int Lv { get; set; }
}
public class ProcPartDoc
{
    [BsonElement("n")] public string N { get; set; } = "";
    [BsonElement("title")] public string Title { get; set; } = "";
    [BsonElement("kind")] public string Kind { get; set; } = "other";
    [BsonElement("blocks")] public List<ProcBlockDoc> Blocks { get; set; } = new();
}
public class ProcAppDoc
{
    [BsonElement("id")] public string Id { get; set; } = "";
    [BsonElement("key")] public string Key { get; set; } = "";
    [BsonElement("title")] public string Title { get; set; } = "";
    [BsonElement("kind")] public string Kind { get; set; } = "text";
    [BsonElement("blocks")] public List<ProcBlockDoc> Blocks { get; set; } = new();
}

/// <summary>A procedure revision. An approved revision is never edited: a change is a new revision.</summary>
public class Procedure
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("code")] public string Code { get; set; } = "";
    [BsonElement("title")] public string Title { get; set; } = "";
    [BsonElement("type")] public string Type { get; set; } = "";
    [BsonElement("phase")] public string Phase { get; set; } = "";
    [BsonElement("rev")] public string Rev { get; set; } = "";
    /// <summary>draft | in_review | resolving | awaiting_approval | waiting_for_checks | approved | superseded</summary>
    [BsonElement("status")] public string Status { get; set; } = "draft";
    [BsonElement("statusAt")] public DateTime? StatusAt { get; set; }
    [BsonElement("owner"), BsonIgnoreIfNull] public ProcPersonDoc? Owner { get; set; }
    [BsonElement("author"), BsonIgnoreIfNull] public ProcPersonDoc? Author { get; set; }
    [BsonElement("reviewer"), BsonIgnoreIfNull] public ProcPersonDoc? Reviewer { get; set; }
    [BsonElement("editedAt")] public DateTime? EditedAt { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    [BsonElement("nextReview"), BsonIgnoreIfDefault] public string NextReview { get; set; } = "";
    /// <summary>the signed PDF in storedFiles ("" = none)</summary>
    [BsonElement("signedPdf"), BsonIgnoreIfDefault] public string SignedPdf { get; set; } = "";
    [BsonElement("prevRev"), BsonIgnoreIfDefault] public string PrevRev { get; set; } = "";
    [BsonElement("overviewNum")] public string OverviewNum { get; set; } = "1";
    /// <summary>how this procedure's steps are numbered: "" follows the company's house style; "dec", "alpha" or "chalpha" is
    /// its own (an import keeps its document's style; final approval fixes it so runs match the signed document)</summary>
    [BsonElement("num"), BsonIgnoreIfDefault] public string Num { get; set; } = "";
    [BsonElement("overview"), BsonIgnoreIfNull] public ProcOverviewDoc? Overview { get; set; }
    [BsonElement("sections")] public List<ProcSectionDoc> Sections { get; set; } = new();
    [BsonElement("steps")] public List<ProcStepDoc> Steps { get; set; } = new();
    [BsonElement("deleted")] public bool Deleted { get; set; }
    [BsonElement("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("createdBy")] public string CreatedBy { get; set; } = "";

    // ---- authoring (New Procedure wizard) ----
    /// <summary>draft: goes through review and approval; approved: an imported approved document, which goes through check gates</summary>
    [BsonElement("route")] public string Route { get; set; } = "draft";
    /// <summary>import | blank | copy</summary>
    [BsonElement("start"), BsonIgnoreIfDefault] public string Start { get; set; } = "";
    [BsonElement("copiedFrom"), BsonIgnoreIfDefault] public string CopiedFrom { get; set; } = "";
    /// <summary>a new revision: the approved procedure it revises (superseded by it when it is approved)</summary>
    [BsonElement("revOf"), BsonIgnoreIfDefault] public string RevOf { get; set; } = "";
    /// <summary>a minor revision (brief 9.4av 5, typo-only changes): it goes straight to approval on the company's lighter route,
    /// with at least the company's number of approvers; it can never skip approval</summary>
    [BsonElement("minor"), BsonIgnoreIfDefault] public bool Minor { get; set; }
    /// <summary>the procedure as reviewers saw it (the editor's document as JSON), kept when it is sent for review (brief 9.4ay)</summary>
    [BsonElement("seen"), BsonIgnoreIfDefault] public string Seen { get; set; } = "";
    /// <summary>what reviewers saw with the accepted suggestions applied, in the order they were accepted: the owner's own
    /// edits while resolving are the difference between this and the procedure (brief 9.4ay gap 1)</summary>
    [BsonElement("shadow"), BsonIgnoreIfDefault] public string Shadow { get; set; } = "";
    /// <summary>each edit the owner saved while resolving: who, when and what (for the audit trail)</summary>
    [BsonElement("ownerEdits")] public List<ProcOwnerEditDoc> OwnerEdits { get; set; } = new();
    [BsonElement("reviewers")] public List<ProcPersonDoc> Reviewers { get; set; } = new();
    [BsonElement("approvers")] public List<ProcPersonDoc> Approvers { get; set; } = new();
    [BsonElement("reviewDays")] public int ReviewDays { get; set; } = 5;
    [BsonElement("approveDays")] public int ApproveDays { get; set; } = 3;
    /// <summary>the author's optional note to reviewers, written when sending for review</summary>
    [BsonElement("reviewNote"), BsonIgnoreIfDefault] public string ReviewNote { get; set; } = "";
    /// <summary>approved import: as written on the signed document</summary>
    [BsonElement("approvedOn"), BsonIgnoreIfDefault] public string ApprovedOn { get; set; } = "";
    [BsonElement("approvedBy")] public List<ProcPersonDoc> ApprovedBy { get; set; } = new();
    /// <summary>the uploaded document in storedFiles (for an approved import it is also the signed copy)</summary>
    [BsonElement("sourceFile"), BsonIgnoreIfDefault] public string SourceFile { get; set; } = "";
    /// <summary>who has it now in the flow (approver, checker), for the list</summary>
    [BsonElement("approver"), BsonIgnoreIfNull] public ProcPersonDoc? Approver { get; set; }
    [BsonElement("checker"), BsonIgnoreIfNull] public ProcPersonDoc? Checker { get; set; }
    /// <summary>suggestions and comments the author still has to answer (resolving)</summary>
    [BsonElement("openItems")] public int OpenItems { get; set; }
    /// <summary>the client id of the request that created it, so a repeated request doesn't create a second one</summary>
    [BsonElement("cid"), BsonIgnoreIfDefault, BsonDefaultValue("")] public string Cid { get; set; } = "";
    /// <summary>goes up by one with every save from the editor; a save based on an older version is refused</summary>
    [BsonElement("version")] public int Version { get; set; }
    /// <summary>client ids of Send for Review requests, so a repeated request isn't sent twice</summary>
    [BsonElement("sendCid"), BsonIgnoreIfDefault] public string SendCid { get; set; } = "";

    // ---- review and resolve ----
    /// <summary>when the review should be finished (set when it is sent for review)</summary>
    [BsonElement("reviewDue"), BsonIgnoreIfNull] public DateTime? ReviewDue { get; set; }
    /// <summary>emails of the reviewers who have finished their review</summary>
    [BsonElement("revDone")] public List<string> RevDone { get; set; } = new();
    /// <summary>reviewers' suggested changes; nothing changes the document until the author accepts one</summary>
    [BsonElement("sugs")] public List<ProcSugDoc> Sugs { get; set; } = new();
    [BsonElement("threads")] public List<ProcThreadDoc> Threads { get; set; } = new();
    /// <summary>👍 Agree: a reviewer backs another reviewer's change (brief 9.4al)</summary>
    [BsonElement("agrees")] public List<ProcAgreeDoc> Agrees { get; set; } = new();

    // ---- approve ----
    /// <summary>when the approvers should have approved (set when it is sent for approval)</summary>
    [BsonElement("approveDue"), BsonIgnoreIfNull] public DateTime? ApproveDue { get; set; }
    /// <summary>approvers who have approved this version (cleared when it is sent back)</summary>
    [BsonElement("approvals")] public List<ProcApprovalDoc> Approvals { get; set; } = new();

    // ---- approved import: check gates ----
    /// <summary>the importer's own check and each other checker's (set when it is published, cleared if a problem is raised)</summary>
    [BsonElement("gates")] public List<ProcGateDoc> Gates { get; set; } = new();
    /// <summary>the last problem a checker raised, shown to the importer until it is published again</summary>
    [BsonElement("problem"), BsonIgnoreIfNull] public ProcProblemDoc? Problem { get; set; }

    // ---- the procedure checker ----
    /// <summary>keys of the checker's findings the author dismissed, so they stay dismissed when it checks again</summary>
    [BsonElement("checkDismissed")] public List<string> CheckDismissed { get; set; } = new();

    // ---- feedback from the field ----
    /// <summary>run comments from the previous revision the author has added as a note or dismissed</summary>
    [BsonElement("fieldDone")] public List<ProcFieldDoneDoc> FieldDone { get; set; } = new();

    // ---- the technical review (AI) ----
    /// <summary>files the author attached to supporting documents so the technical review can read them (by the line's text)</summary>
    [BsonElement("refFiles"), BsonIgnoreIfNull] public List<ProcRefFileDoc>? RefFiles { get; set; }
}

/// <summary>A supporting document line ("P&amp;ID 1234-001 Fuel gas") and the file attached to it.</summary>
public class ProcRefFileDoc
{
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("file")] public DryFile File { get; set; } = new();
}

/// <summary>One run of the technical review (AI), kept as a log: who ran it, on which version, the documents it read (with a
/// fingerprint of each), the prompt version, the model and its whole answer. Findings never change the procedure by themselves.
/// State: running | done | failed.</summary>
public class ProcTechRun
{
    [BsonId] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("procedureId")] public string ProcedureId { get; set; } = "";
    [BsonElement("rev")] public string Rev { get; set; } = "";
    [BsonElement("version")] public int Version { get; set; }
    [BsonElement("state")] public string State { get; set; } = "running";
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("doneAt"), BsonIgnoreIfNull] public DateTime? DoneAt { get; set; }
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    /// <summary>claude | stand-in (local tests only)</summary>
    [BsonElement("reviewer")] public string Reviewer { get; set; } = "";
    [BsonElement("model"), BsonIgnoreIfDefault] public string Model { get; set; } = "";
    [BsonElement("promptVersion")] public string PromptVersion { get; set; } = "";
    [BsonElement("docs")] public List<ProcTechReadDoc> Docs { get; set; } = new();
    /// <summary>sha256 of the procedure text that was sent</summary>
    [BsonElement("procSha"), BsonIgnoreIfDefault] public string ProcSha { get; set; } = "";
    /// <summary>the model's whole answer, as received</summary>
    [BsonElement("output"), BsonIgnoreIfDefault] public string Output { get; set; } = "";
    [BsonElement("findings")] public List<ProcTechFindingDoc> Findings { get; set; } = new();
    [BsonElement("stopReason"), BsonIgnoreIfDefault] public string StopReason { get; set; } = "";
    [BsonElement("inTok"), BsonIgnoreIfDefault] public long InTok { get; set; }
    [BsonElement("outTok"), BsonIgnoreIfDefault] public long OutTok { get; set; }
    [BsonElement("error"), BsonIgnoreIfDefault] public string Error { get; set; } = "";
}

/// <summary>A supporting document as the review saw it: Read false says why it wasn't read (no file, a type it can't read, too big).</summary>
public class ProcTechReadDoc
{
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("fileId"), BsonIgnoreIfDefault] public string FileId { get; set; } = "";
    [BsonElement("name"), BsonIgnoreIfDefault] public string Name { get; set; } = "";
    [BsonElement("type"), BsonIgnoreIfDefault] public string Type { get; set; } = "";
    [BsonElement("size"), BsonIgnoreIfDefault] public long Size { get; set; }
    [BsonElement("sha256"), BsonIgnoreIfDefault] public string Sha256 { get; set; } = "";
    [BsonElement("read")] public bool Read { get; set; }
    [BsonElement("why"), BsonIgnoreIfDefault] public string Why { get; set; } = "";
}

/// <summary>A technical finding. Step: the step's ref ("4.3.5"), a section key, or "" for the overview. Kind: missing_step | valve |
/// tag | question | other. Fix: the step rewritten (or ""); Add: a step to add after it (or "").</summary>
public class ProcTechFindingDoc
{
    [BsonElement("step")] public string Step { get; set; } = "";
    /// <summary>the step's or section's id when the review ran ("ov" for the overview or a number not in the procedure)</summary>
    [BsonElement("at")] public string At { get; set; } = "ov";
    [BsonElement("kind")] public string Kind { get; set; } = "";
    [BsonElement("title")] public string Title { get; set; } = "";
    [BsonElement("why")] public string Why { get; set; } = "";
    [BsonElement("source")] public string Source { get; set; } = "";
    [BsonElement("fix"), BsonIgnoreIfDefault] public string Fix { get; set; } = "";
    [BsonElement("add"), BsonIgnoreIfDefault] public string Add { get; set; } = "";
}

/// <summary>A run comment from the previous revision that the author has handled. State: used (added as a note) | dismissed.</summary>
public class ProcFieldDoneDoc
{
    [BsonElement("id")] public string Id { get; set; } = "";
    [BsonElement("state")] public string State { get; set; } = "";
}

/// <summary>Company procedure rules for the checker (screen 59), one per workspace (Id = workspace id). A rule not listed
/// is on, at its default importance; an empty word list means the default list.</summary>
public class ProcCheckRules
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("on")] public Dictionary<string, bool> On { get; set; } = new();
    [BsonElement("level")] public Dictionary<string, string> Level { get; set; } = new();
    [BsonElement("verbs")] public List<string> Verbs { get; set; } = new();
    [BsonElement("vague")] public List<string> Vague { get; set; } = new();
    [BsonElement("maxWords")] public int MaxWords { get; set; } = 20;
    /// <summary>how steps are numbered on screen (brief 9.4: a display format, not data): dec 4.1, 4.1.1 | alpha A, A.01 | chalpha 4A, 4A.1</summary>
    [BsonElement("num"), BsonIgnoreIfDefault] public string Num { get; set; } = "";
    /// <summary>the warning label types' names and meanings (empty = Warning, Caution, Note); a "danger" label adds a fourth type (ANSI Z535 / ISO 3864)</summary>
    [BsonElement("labels")] public List<ProcLabelDoc> Labels { get; set; } = new();
    /// <summary>per procedure type: how many people check an approved import, and the default reviewers, approvers and times</summary>
    [BsonElement("types")] public List<ProcTypeDefDoc> Types { get; set; } = new();
    /// <summary>the company has switched the technical review (AI) on; it only runs when the server also has the AI service's key</summary>
    [BsonElement("tech"), BsonIgnoreIfDefault] public bool Tech { get; set; }
    /// <summary>the approval route for minor revisions (brief 9.4av 5): how many approvers one needs, 1 to 3 (0 = the default, 1).
    /// It is lighter than a full revision (no review round) but can never be turned off.</summary>
    [BsonElement("minorApprovers"), BsonIgnoreIfDefault] public int MinorApprovers { get; set; }
    /// <summary>notifications (brief 9.4aw): per event, the company's email and Teams setting (missing = the default)</summary>
    [BsonElement("notices"), BsonIgnoreIfNull] public Dictionary<string, ProcNoticeChanDoc>? Notices { get; set; }
    /// <summary>every change: who, when and what changed</summary>
    [BsonElement("log")] public List<ProcRulesLogDoc> Log { get; set; } = new();
}

/// <summary>A warning label type: K = danger | warning | caution | note.</summary>
public class ProcLabelDoc
{
    [BsonElement("k")] public string K { get; set; } = "";
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("means"), BsonIgnoreIfDefault] public string Means { get; set; } = "";
}

/// <summary>Company settings for one procedure type (brief 9.3, 9.4t).</summary>
public class ProcTypeDefDoc
{
    [BsonElement("type")] public string Type { get; set; } = "";
    /// <summary>people besides the importer who check an approved import before it goes live (0 to 2)</summary>
    [BsonElement("checkers")] public int Checkers { get; set; } = 1;
    [BsonElement("reviewers")] public List<ProcPersonDoc> Reviewers { get; set; } = new();
    [BsonElement("approvers")] public List<ProcPersonDoc> Approvers { get; set; } = new();
    [BsonElement("reviewDays")] public int ReviewDays { get; set; } = 5;
    [BsonElement("approveDays")] public int ApproveDays { get; set; } = 3;
}

public class ProcRulesLogDoc
{
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("what")] public string What { get; set; } = "";
}

/// <summary>A reusable step (brief 9.4 "Saved steps"): offered in the editor as a match for a new step's wording.
/// Procedures that use it point to it from the step (ProcStepDoc.Saved); how many do is counted, not stored.</summary>
public class ProcSavedStep
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("roles")] public List<string> Roles { get; set; } = new();
    [BsonElement("other"), BsonIgnoreIfDefault] public string Other { get; set; } = "";
    [BsonElement("info"), BsonIgnoreIfDefault] public string Info { get; set; } = "";
    [BsonElement("reading"), BsonIgnoreIfNull] public ProcReadingDoc? Reading { get; set; }
    [BsonElement("by"), BsonIgnoreIfNull] public ProcPersonDoc? By { get; set; }
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("deleted")] public bool Deleted { get; set; }
    /// <summary>the client id of the request that created it, so a repeated request doesn't create a second one</summary>
    [BsonElement("cid"), BsonIgnoreIfDefault] public string Cid { get; set; } = "";
}

/// <summary>One check gate of an approved import. Kind: importer | person. State: pending | confirmed.</summary>
public class ProcGateDoc
{
    [BsonElement("kind")] public string Kind { get; set; } = "person";
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("state")] public string State { get; set; } = "pending";
    [BsonElement("at"), BsonIgnoreIfNull] public DateTime? At { get; set; }
}

public class ProcProblemDoc
{
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; }
}

public class ProcApprovalDoc
{
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; }
    /// <summary>the approver's optional comment (9.4ao, screen 70b)</summary>
    [BsonElement("comment"), BsonIgnoreIfDefault] public string Comment { get; set; } = "";
}

/// <summary>An edit the owner saved while resolving (9.4ay gap 1): the step or section (Kind step | sec | ov), its number
/// then, the field (text, info, notes, reading, holdPoint, roles, …, or add | del), who and when.</summary>
public class ProcOwnerEditDoc
{
    [BsonElement("kind")] public string Kind { get; set; } = "step";
    [BsonElement("on")] public string On { get; set; } = "";
    [BsonElement("ref"), BsonIgnoreIfDefault] public string Ref { get; set; } = "";
    [BsonElement("field")] public string Field { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
}

/// <summary>A suggested change from a reviewer. Type: text | add | del | move | patch (suggesting mode, brief 9.4y), or the
/// older one-at-a-time kinds limit | hp | roles | note | pic. State: open | accepted | rejected | withdrawn.</summary>
public class ProcSugDoc
{
    [BsonElement("id")] public string Id { get; set; } = "";
    [BsonElement("cid"), BsonIgnoreIfDefault] public string Cid { get; set; } = "";
    [BsonElement("type")] public string Type { get; set; } = "";
    /// <summary>the step it changes (for "add": the step the new one goes after)</summary>
    [BsonElement("step")] public string Step { get; set; } = "";
    /// <summary>the section the step was in, so an added step still has a place if the step before it goes</summary>
    [BsonElement("sec"), BsonIgnoreIfDefault] public string Sec { get; set; } = "";
    /// <summary>the step's number when it was suggested</summary>
    [BsonElement("ref"), BsonIgnoreIfDefault] public string Ref { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
    [BsonElement("st")] public string St { get; set; } = "open";
    [BsonElement("why"), BsonIgnoreIfDefault] public string Why { get; set; } = "";
    [BsonElement("doneBy"), BsonIgnoreIfNull] public ProcPersonDoc? DoneBy { get; set; }
    [BsonElement("doneAt"), BsonIgnoreIfNull] public DateTime? DoneAt { get; set; }
    /// <summary>text: the wording before and after; add: the new step's wording (To)</summary>
    [BsonElement("from"), BsonIgnoreIfDefault] public string From { get; set; } = "";
    [BsonElement("to"), BsonIgnoreIfDefault] public string To { get; set; } = "";
    /// <summary>limit: the limits before and after (null = not set)</summary>
    [BsonElement("fromMin"), BsonIgnoreIfNull] public double? FromMin { get; set; }
    [BsonElement("fromMax"), BsonIgnoreIfNull] public double? FromMax { get; set; }
    [BsonElement("min"), BsonIgnoreIfNull] public double? Min { get; set; }
    [BsonElement("max"), BsonIgnoreIfNull] public double? Max { get; set; }
    /// <summary>hp: make it a hold point (true) or stop it being one (false)</summary>
    [BsonElement("hp"), BsonIgnoreIfNull] public bool? Hp { get; set; }
    /// <summary>roles and add: the action parties (and the name for Others)</summary>
    [BsonElement("roles"), BsonIgnoreIfNull] public List<string>? Roles { get; set; }
    [BsonElement("fromRoles"), BsonIgnoreIfNull] public List<string>? FromRoles { get; set; }
    [BsonElement("other"), BsonIgnoreIfDefault] public string Other { get; set; } = "";
    /// <summary>add: the id the new step gets</summary>
    [BsonElement("newId"), BsonIgnoreIfDefault] public string NewId { get; set; } = "";
    [BsonElement("note"), BsonIgnoreIfNull] public ProcNoteDoc? Note { get; set; }
    [BsonElement("pic"), BsonIgnoreIfNull] public ProcPicDoc? Pic { get; set; }
    /// <summary>what it changes: step (Step = step id), sec (Step = section id) or ov (the overview)</summary>
    [BsonElement("kind"), BsonIgnoreIfDefault] public string Kind { get; set; } = "";
    /// <summary>patch: the field it sets (text, info, notes, reading, holdPoint, … title, init, fin, summary, prereq, …)</summary>
    [BsonElement("field"), BsonIgnoreIfDefault] public string Field { get; set; } = "";
    /// <summary>the new value as JSON (patch: the field; add: the whole new step; move: {after, sec})</summary>
    [BsonElement("value"), BsonIgnoreIfDefault] public string Value { get; set; } = "";
    /// <summary>the value before, as JSON: when suggested (to show the change) and, once accepted, when it was accepted (to undo it)</summary>
    [BsonElement("prev"), BsonIgnoreIfDefault] public string Prev { get; set; } = "";
    /// <summary>once accepted: the value it left, as JSON; undo only goes back if nothing has changed it since</summary>
    [BsonElement("applied"), BsonIgnoreIfDefault] public string Applied { get; set; } = "";
    /// <summary>how the reviewer's screen described it ("Make it a hold point")</summary>
    [BsonElement("label"), BsonIgnoreIfDefault] public string Label { get; set; } = "";
    /// <summary>add and move: the step it goes after ("" = first in Sec)</summary>
    [BsonElement("after"), BsonIgnoreIfDefault] public string After { get; set; } = "";
    /// <summary>pictures and documents the reviewer uploaded for it (checked as theirs when suggested)</summary>
    [BsonElement("files")] public List<DryFile> Files { get; set; } = new();
    [BsonElement("reps")] public List<ProcReplyDoc> Reps { get; set; } = new();
}

/// <summary>A reviewer's private working copy of the revision in review (suggesting mode, brief 9.4y): the editor's document
/// as JSON, with steps the reviewer wants deleted marked rvDel. Saved as they edit; turned into suggestions when they finish.</summary>
public class ProcReviewCopy
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("procedureId")] public string ProcedureId { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("json")] public string Json { get; set; } = "";
    [BsonElement("seq")] public long Seq { get; set; }
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    public static string Key(string procId, string email) => $"{procId}|{email.ToLowerInvariant()}";
}

/// <summary>A comment on a step (Step = step id), a section (Kind sec, Step = section id), the overview (Kind ov) or the
/// whole procedure (Step = ""), with replies.</summary>
public class ProcThreadDoc
{
    [BsonElement("id")] public string Id { get; set; } = "";
    [BsonElement("cid"), BsonIgnoreIfDefault] public string Cid { get; set; } = "";
    [BsonElement("step"), BsonIgnoreIfDefault] public string Step { get; set; } = "";
    [BsonElement("kind"), BsonIgnoreIfDefault] public string Kind { get; set; } = "";
    [BsonElement("ref"), BsonIgnoreIfDefault] public string Ref { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("reps")] public List<ProcReplyDoc> Reps { get; set; } = new();
    /// <summary>open | resolved</summary>
    [BsonElement("st")] public string St { get; set; } = "open";
    [BsonElement("doneBy"), BsonIgnoreIfNull] public ProcPersonDoc? DoneBy { get; set; }
    [BsonElement("doneAt"), BsonIgnoreIfNull] public DateTime? DoneAt { get; set; }
}

/// <summary>One reviewer agreeing with another's change: a suggestion (Sug), or while its reviewer is still working, the
/// change in their copy (Of: their email, Key: the change's key). When they finish, Sug is filled in.</summary>
public class ProcAgreeDoc
{
    [BsonElement("sug"), BsonIgnoreIfDefault] public string Sug { get; set; } = "";
    [BsonElement("of"), BsonIgnoreIfDefault] public string Of { get; set; } = "";
    [BsonElement("key"), BsonIgnoreIfDefault] public string Key { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
}

public class ProcReplyDoc
{
    [BsonElement("cid"), BsonIgnoreIfDefault] public string Cid { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
    [BsonElement("text")] public string Text { get; set; } = "";
}

public class ProcHoldDoc
{
    [BsonElement("reason")] public string Reason { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
}

/// <summary>What has happened to a step in a run: done, signed (waiting for its independent check) or on hold.</summary>
/// <summary>One line-up item in a run (9.4az): ticked as required, or found otherwise and then set right ("set") or
/// accepted as found with a reason ("accepted"). Who and when are kept here only; the run screen shows just the tick.</summary>
public class ProcLuItemDoc
{
    [BsonElement("ref")] public string Ref { get; set; } = "";
    /// <summary>the item's place in the step's list, and its number and tag as they were (for the record)</summary>
    [BsonElement("i")] public int I { get; set; }
    [BsonElement("n"), BsonIgnoreIfDefault] public string N { get; set; } = "";
    [BsonElement("tag"), BsonIgnoreIfDefault] public string Tag { get; set; } = "";
    [BsonElement("req"), BsonIgnoreIfDefault] public string Req { get; set; } = "";
    [BsonElement("ok")] public bool Ok { get; set; }
    [BsonElement("found"), BsonIgnoreIfDefault] public string Found { get; set; } = "";
    [BsonElement("note"), BsonIgnoreIfDefault] public string Note { get; set; } = "";
    [BsonElement("res"), BsonIgnoreIfDefault] public string Res { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
    [BsonElement("resAt")] public DateTime? ResAt { get; set; }
}

public class ProcStepState
{
    [BsonElement("ref")] public string Ref { get; set; } = "";
    /// <summary>done | signed | on_hold</summary>
    [BsonElement("status")] public string Status { get; set; } = "done";
    [BsonElement("by"), BsonIgnoreIfNull] public ProcPersonDoc? By { get; set; }
    /// <summary>signed by the shift lead for this crew member, who has no app account (30 Dec)</summary>
    [BsonElement("for"), BsonIgnoreIfNull] public ProcPersonDoc? For { get; set; }
    [BsonElement("at")] public DateTime? At { get; set; }
    /// <summary>recorded details as label/value pairs</summary>
    [BsonElement("values")] public List<string[]> Values { get; set; } = new();
    [BsonElement("hold"), BsonIgnoreIfNull] public ProcHoldDoc? Hold { get; set; }
    [BsonElement("late")] public bool Late { get; set; }
}

/// <summary>A reading outside its limits, sent to the run's shift lead. Kept as it was answered.</summary>
public class ProcDeviationDoc
{
    [BsonElement("ref")] public string Ref { get; set; } = "";
    [BsonElement("value")] public double Value { get; set; }
    /// <summary>pending | accepted | rejected</summary>
    [BsonElement("status")] public string Status { get; set; } = "pending";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
    [BsonElement("to"), BsonIgnoreIfNull] public ProcPersonDoc? To { get; set; }
    [BsonElement("answeredBy"), BsonIgnoreIfNull] public ProcPersonDoc? AnsweredBy { get; set; }
    [BsonElement("answeredAt")] public DateTime? AnsweredAt { get; set; }
    [BsonElement("reason"), BsonIgnoreIfDefault] public string Reason { get; set; } = "";
}

public class ProcHandoverDoc
{
    [BsonElement("id")] public string Id { get; set; } = "";
    [BsonElement("ref")] public string Ref { get; set; } = "";
    [BsonElement("role")] public string Role { get; set; } = "";
    [BsonElement("from")] public ProcPersonDoc From { get; set; } = new();
    [BsonElement("to")] public ProcPersonDoc To { get; set; } = new();
    [BsonElement("note")] public string Note { get; set; } = "";
    [BsonElement("value"), BsonIgnoreIfDefault] public string Value { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; }
    [BsonElement("acceptedAt")] public DateTime? AcceptedAt { get; set; }
}

public class ProcPauseDoc
{
    [BsonElement("reason")] public string Reason { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; }
    [BsonElement("resumedAt")] public DateTime? ResumedAt { get; set; }
    [BsonElement("resumedBy"), BsonIgnoreIfNull] public ProcPersonDoc? ResumedBy { get; set; }
}

/// <summary>One run of a procedure revision. Every change replaces the document only if Version is still the one read,
/// so two people acting at the same moment can't overwrite each other (the second is checked again and gets a clear answer).</summary>
public class ProcRun
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("procedureId")] public string ProcedureId { get; set; } = "";
    /// <summary>not_started | running | paused | complete | closed_out</summary>
    [BsonElement("state")] public string State { get; set; } = "not_started";
    [BsonElement("startedAt")] public DateTime? StartedAt { get; set; }
    [BsonElement("startedBy"), BsonIgnoreIfNull] public ProcPersonDoc? StartedBy { get; set; }
    /// <summary>by step role: panel, field, super, and lead (the shift lead, who answers deviations and checks)</summary>
    [BsonElement("crew")] public Dictionary<string, ProcPersonDoc> Crew { get; set; } = new();
    /// <summary>people in the procedure's extra crew roles (30 Dec), on the record only; absent when there are none</summary>
    [BsonElement("extra"), BsonIgnoreIfNull] public List<ProcExtraDoc>? Extra { get; set; }
    [BsonElement("steps")] public List<ProcStepState> Steps { get; set; } = new();
    /// <summary>line-up items checked so far (9.4az), one per item of a line-up step; kept after the step is confirmed</summary>
    [BsonElement("lu")] public List<ProcLuItemDoc> Lu { get; set; } = new();
    [BsonElement("paused"), BsonIgnoreIfNull] public ProcPauseDoc? Paused { get; set; }
    [BsonElement("devs")] public List<ProcDeviationDoc> Devs { get; set; } = new();
    [BsonElement("handovers")] public List<ProcHandoverDoc> Handovers { get; set; } = new();
    [BsonElement("completedAt")] public DateTime? CompletedAt { get; set; }
    [BsonElement("closedAt")] public DateTime? ClosedAt { get; set; }
    [BsonElement("closedBy"), BsonIgnoreIfNull] public ProcPersonDoc? ClosedBy { get; set; }
    [BsonElement("closeNote"), BsonIgnoreIfDefault] public string CloseNote { get; set; } = "";
    /// <summary>why a procedure that runs once (start-up, commissioning) is being run again</summary>
    [BsonElement("reason"), BsonIgnoreIfDefault] public string Reason { get; set; } = "";
    /// <summary>every pause, kept after it is resumed (the run's history shows the time paused)</summary>
    [BsonElement("pauses")] public List<ProcPauseDoc> Pauses { get; set; } = new();
    /// <summary>the procedure's id while the run is going or waiting to be closed out, absent after: a unique index on it
    /// means a procedure never has two such runs, even if two people press Start at the same moment</summary>
    [BsonElement("live"), BsonIgnoreIfNull] public string? Live { get; set; }
    [BsonElement("version")] public long Version { get; set; }
    /// <summary>client ids of the last actions, so a repeated request (bad connection) isn't done twice</summary>
    [BsonElement("cids")] public List<string> Cids { get; set; } = new();
}

/// <summary>A comment on a step, or a one-line system note (sys: hold, resume, handover, took_over, dev_reported…).
/// The writer may edit or delete their own comment until the step is signed off; system notes are never changed.</summary>
public class ProcCommentDoc
{
    [BsonId] public string Id { get; set; } = ObjectId.GenerateNewId().ToString();
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("procedureId")] public string ProcedureId { get; set; } = "";
    [BsonElement("runId")] public string RunId { get; set; } = "";
    [BsonElement("ref")] public string Ref { get; set; } = "";
    [BsonElement("by")] public ProcPersonDoc By { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("files")] public List<DryFile> Files { get; set; } = new();
    [BsonElement("mentions")] public List<string> Mentions { get; set; } = new();
    [BsonElement("sys"), BsonIgnoreIfDefault] public string Sys { get; set; } = "";
    [BsonElement("editedAt")] public DateTime? EditedAt { get; set; }
    [BsonElement("deleted")] public bool Deleted { get; set; }
    /// <summary>system notes (hold, deviation, check) have no client id and save none: the unique index (runId, cid) only skips
    /// documents without the field, so a second "" in a run would clash</summary>
    [BsonElement("cid"), BsonIgnoreIfDefault, BsonDefaultValue("")] public string Cid { get; set; } = "";
}

/// <summary>The activity log: one line per action. Only ever inserted.</summary>
public class ProcEventDoc
{
    [BsonId] public long Id { get; set; }
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("procedureId")] public string ProcedureId { get; set; } = "";
    [BsonElement("runId"), BsonIgnoreIfDefault] public string RunId { get; set; } = "";
    /// <summary>start, sign, undo, comment, photo, file, comment_edit, comment_delete, hold, resume, handover, take_over,
    /// deviation, dev_accept, dev_reject, check, send_back, read_overview</summary>
    [BsonElement("verb")] public string Verb { get; set; } = "";
    [BsonElement("ref"), BsonIgnoreIfDefault] public string Ref { get; set; } = "";
    [BsonElement("by")] public string By { get; set; } = "";
    [BsonElement("byName")] public string ByName { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("cid"), BsonIgnoreIfDefault] public string Cid { get; set; } = "";
    /// <summary>what was recorded (values, reason, note, the text before an edit)</summary>
    [BsonElement("detail"), BsonIgnoreIfDefault] public string Detail { get; set; } = "";
}

/// <summary>Someone has opened the overview of a revision ("Read" in Contents).</summary>
public class ProcReadDoc
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("procedureId")] public string ProcedureId { get; set; } = "";
    [BsonElement("rev")] public string Rev { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    public static string Key(string procId, string rev, string email) => $"{procId}|{rev}|{email.ToLowerInvariant()}";
}

/// <summary>A workspace member's step roles (panel, field, super) and position, for the hand-over picker. Set by people who manage the workspace.</summary>
public class ProcPersonTag
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("email")] public string Email { get; set; } = "";
    [BsonElement("roles")] public List<string> Roles { get; set; } = new();
    [BsonElement("pos"), BsonIgnoreIfDefault] public string Pos { get; set; } = "";
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("updatedBy")] public string UpdatedBy { get; set; } = "";
    public static string Key(string ws, string email) => $"{ws}:{email.ToLowerInvariant()}";
}

/// <summary>A remembered import layout (brief 9.4aq d): how a document laid out this way was read, per workspace.
/// Id = workspace + ":" + fingerprint. Labels only, never values from a document.</summary>
public class ProcLayout
{
    public static string Key(string ws, string fp) => $"{ws}:{fp}";
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("ws")] public string Ws { get; set; } = "";
    [BsonElement("fp")] public string Fp { get; set; } = "";
    /// <summary>the step table's header row and its columns (-1 = none)</summary>
    [BsonElement("step"), BsonIgnoreIfNull] public ProcLayoutStep? Step { get; set; }
    /// <summary>field (title, code, rev, approvedOn) → the front-page label that holds it</summary>
    [BsonElement("fields")] public Dictionary<string, string> Fields { get; set; } = new();
    /// <summary>how the sections are numbered: alpha (A, A.01) or dec (4.1, 4.1.1)</summary>
    [BsonElement("num"), BsonIgnoreIfDefault] public string Num { get; set; } = "";
    [BsonElement("uses")] public int Uses { get; set; }
    [BsonElement("by")] public string By { get; set; } = "";
    [BsonElement("at")] public DateTime At { get; set; }
}

public class ProcLayoutStep
{
    [BsonElement("hdr")] public List<string> Hdr { get; set; } = new();
    [BsonElement("sn")] public int Sn { get; set; } = -1;
    [BsonElement("act")] public int Act { get; set; } = -1;
    [BsonElement("info")] public int Info { get; set; } = -1;
    [BsonElement("party")] public int Party { get; set; } = -1;
    [BsonElement("sign")] public int Sign { get; set; } = -1;
}

/// <summary>An in-app notification (brief 9.4aw): made on the server only, when something happens that the recipient needs to know about.
/// The screen builds its sentence from Type and P, so the wording can change without touching stored rows.</summary>
public class ProcNotice
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("ws")] public string WorkspaceId { get; set; } = "";
    /// <summary>the recipient's email, lower-case</summary>
    [BsonElement("to")] public string To { get; set; } = "";
    /// <summary>review_asked | reviewer_done | all_done | reply | mention | to_approval | approved | returned | live | due | overdue | import_done | lu_not</summary>
    [BsonElement("type")] public string Type { get; set; } = "";
    [BsonElement("proc")] public string ProcedureId { get; set; } = "";
    /// <summary>where it opens: review | resolve | approve | edit | run | view</summary>
    [BsonElement("stage"), BsonIgnoreIfDefault] public string Stage { get; set; } = "";
    /// <summary>the step's id in the document (opens that step), and its number as shown</summary>
    [BsonElement("step"), BsonIgnoreIfDefault] public string Step { get; set; } = "";
    [BsonElement("ref"), BsonIgnoreIfDefault] public string Ref { get; set; } = "";
    [BsonElement("run"), BsonIgnoreIfDefault] public string RunId { get; set; } = "";
    /// <summary>who did it (null for the system's own: due dates, imports)</summary>
    [BsonElement("actor"), BsonIgnoreIfNull] public ProcPersonDoc? Actor { get; set; }
    /// <summary>the words the sentence needs: title, rev, counts, a quote, the due date</summary>
    [BsonElement("p")] public Dictionary<string, string> P { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("readAt"), BsonIgnoreIfNull] public DateTime? ReadAt { get; set; }
    /// <summary>set for notices that must be made once only (due and overdue reminders): unique with To</summary>
    [BsonElement("key"), BsonIgnoreIfNull] public string? Key { get; set; }
}

/// <summary>A person's own choices of channel per event (in-app is always on). Id = ws|email.</summary>
public class ProcNoticePrefs
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("email")] public Dictionary<string, bool> Email { get; set; } = new();
    [BsonElement("teams")] public Dictionary<string, bool> Teams { get; set; } = new();
    public static string Key(string ws, string email) => $"{ws}|{email.Trim().ToLowerInvariant()}";
}

/// <summary>An email or Teams message composed for a notice. Nothing sends these yet: every row is "held" until NLNG IT approves the channels.</summary>
public class ProcNoticeOut
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("ws")] public string WorkspaceId { get; set; } = "";
    [BsonElement("notice")] public string NoticeId { get; set; } = "";
    /// <summary>email | teams</summary>
    [BsonElement("chan")] public string Channel { get; set; } = "";
    [BsonElement("to")] public string To { get; set; } = "";
    [BsonElement("subject")] public string Subject { get; set; } = "";
    [BsonElement("body")] public string Body { get; set; } = "";
    [BsonElement("status")] public string Status { get; set; } = "held";
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>The company's channel setting for one event: whether email and Teams may be used, and on for people who haven't chosen.</summary>
public class ProcNoticeChanDoc
{
    [BsonElement("email")] public bool Email { get; set; }
    [BsonElement("teams")] public bool Teams { get; set; }
}
