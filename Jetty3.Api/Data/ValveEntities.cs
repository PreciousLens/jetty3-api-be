using MongoDB.Bson.Serialization.Attributes;

namespace Jetty3.Api.Data;

/// <summary>Valve Line-up tab (1 Jan): one valve, MOV, UZV or HIC and the position it has to be in before start-up (Required), what it is
/// in the field, and who verified it. Kept in its own collection (valveItems), like Spades and Blinds, so people can update valves at the
/// same time. A valve is in one group (a header, a pump, a vent header…). The same tag can be listed twice (in two groups, or on two
/// drawings), so a valve is known by its id; an import matches by tag, group and P&amp;ID. Required and field positions are words
/// (Open, Closed, 25% open, TBC…); actuated valves also have a mode (Auto or Manual).
/// Verified = the field position (and mode, when one is required) matches, and the valve's verifier or an administrator saw it in the field.</summary>
public class ValveItem
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    /// <summary>order in the list (the import's row order)</summary>
    [BsonElement("seq")] public int Seq { get; set; }
    [BsonElement("tag")] public string Tag { get; set; } = "";
    [BsonElement("type")] public string Type { get; set; } = "";
    [BsonElement("group")] public string Group { get; set; } = "";
    [BsonElement("line")] public string Line { get; set; } = "";
    [BsonElement("loc")] public string Location { get; set; } = "";
    /// <summary>the P&amp;ID (drawing number and sheet) it is on</summary>
    [BsonElement("pid")] public string Pid { get; set; } = "";
    [BsonElement("req")] public string Req { get; set; } = "";
    /// <summary>Auto or Manual, for actuated valves; "" = no mode required</summary>
    [BsonElement("reqMode")] public string ReqMode { get; set; } = "";
    [BsonElement("field")] public string Field { get; set; } = "";
    [BsonElement("fieldMode")] public string FieldMode { get; set; } = "";
    /// <summary>email of the person who verified it; "" = not verified</summary>
    [BsonElement("verBy")] public string VerBy { get; set; } = "";
    [BsonElement("verName")] public string VerName { get; set; } = "";
    [BsonElement("verAt")] public DateTime? VerAt { get; set; }
    [BsonElement("verAdmin")] public bool VerAdmin { get; set; }
    /// <summary>email of the one person to verify it ("" = nobody yet); the screen calls it "To be verified by"</summary>
    [BsonElement("owner")] public string Owner { get; set; } = "";
    [BsonElement("ownerName")] public string OwnerName { get; set; } = "";
    /// <summary>a note from the list (its Comments column), pinned in the drawer's comments</summary>
    [BsonElement("notes")] public string Notes { get; set; } = "";
    /// <summary>where it is ringed on one of the marked-up P&amp;IDs (which PDF, page, circle); null = not located</summary>
    [BsonElement("mark"), BsonIgnoreIfNull] public SpadeMark? Mark { get; set; }
    [BsonElement("deleted")] public bool Deleted { get; set; }
    [BsonElement("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("createdBy")] public string CreatedBy { get; set; } = "";
}

/// <summary>Valve Line-up tab: a comment (cm) or a change the app records itself (sys), on one valve.</summary>
public class ValveEvent
{
    [BsonId] public long Id { get; set; }
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("itemId")] public string ItemId { get; set; } = "";
    [BsonElement("kind")] public string Kind { get; set; } = "cm";
    [BsonElement("text")] public string Text { get; set; } = "";
    [BsonElement("files")] public List<DryFile> Files { get; set; } = new();
    [BsonElement("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [BsonElement("by")] public string By { get; set; } = "";
    [BsonElement("byName")] public string ByName { get; set; } = "";
}
