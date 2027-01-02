using MongoDB.Bson.Serialization.Attributes;

namespace Jetty3.Api.Data;

/// <summary>Spades and Blinds tab: what one item has to be at a stage (start-up, or after first loading) and what it is in the field.
/// Verified = the field position matches and the item's owner (or an administrator) said they saw it in the field.
/// A verification by someone who no longer owns the item needs doing again.</summary>
public class SpadeStage
{
    [BsonElement("req")] public string Req { get; set; } = "";
    [BsonElement("field")] public string Field { get; set; } = "";
    /// <summary>email of the person who verified it; "" = not verified</summary>
    [BsonElement("verBy")] public string VerBy { get; set; } = "";
    [BsonElement("verName")] public string VerName { get; set; } = "";
    [BsonElement("verAt")] public DateTime? VerAt { get; set; }
    /// <summary>the verifier was an administrator, so the verification stands whoever owns the item</summary>
    [BsonElement("verAdmin")] public bool VerAdmin { get; set; }
}

/// <summary>Where an item is circled on the marked-up P&amp;ID (1 Jan): a PDF uploaded through the tab, the page (from 1) and the
/// circle, in PDF points as the file gives them (x0, y0, x1, y1; y up from the bottom of the unrotated page). The screen finds these
/// itself from the mark-up's callouts; an administrator can also set or clear one item's.</summary>
public class SpadeMark
{
    [BsonElement("file")] public string File { get; set; } = "";
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("page")] public int Page { get; set; }
    [BsonElement("rect")] public double[] Rect { get; set; } = Array.Empty<double>();
    /// <summary>2 Jan: placed by hand (an administrator moved or resized the ring on the sheet); "Re-locate" leaves it where it is</summary>
    [BsonElement("hand"), BsonIgnoreIfDefault] public bool Hand { get; set; }
}

public class SpadeLink
{
    [BsonElement("name")] public string Name { get; set; } = "";
    [BsonElement("url")] public string Url { get; set; } = "";
}

/// <summary>Spades and Blinds tab: one red spade, spade or spectacle blind at one stage. Kept in its own collection (spadeItems), not in the
/// workspace document, so owners can update their items at the same time. Only red spades have a tie-in number.
/// Each entry is Pre-Startup or Post-Startup, never both (1 Jan): the same reference can be in both lists as two separate entries,
/// each with its own details, positions, comments and files. Its positions are in Su (Pre-Startup) or Pl (Post-Startup).</summary>
public class SpadeItem
{
    [BsonId] public string Id { get; set; } = "";
    [BsonElement("workspaceId")] public string WorkspaceId { get; set; } = "";
    [BsonElement("ref")] public string Ref { get; set; } = "";
    /// <summary>Red spade, Spade or Spectacle blind</summary>
    [BsonElement("type")] public string Type { get; set; } = "";
    [BsonElement("line")] public string Line { get; set; } = "";
    [BsonElement("loc")] public string Location { get; set; } = "";
    [BsonElement("pefs")] public string Pefs { get; set; } = "";
    [BsonElement("tie")] public string TieIn { get; set; } = "";
    [BsonElement("tieD")] public string TieInDesc { get; set; } = "";
    [BsonElement("ins")] public string Insulation { get; set; } = "";
    [BsonElement("swing")] public bool SwingBack { get; set; }
    [BsonElement("notes")] public string Notes { get; set; } = "";
    /// <summary>email of the one person accountable for it ("" = nobody yet)</summary>
    [BsonElement("owner")] public string Owner { get; set; } = "";
    [BsonElement("ownerName")] public string OwnerName { get; set; } = "";
    /// <summary>"su" Pre-Startup or "pl" Post-Startup. "" = saved before 1 Jan: Post-Startup if it only has Pl positions, otherwise Pre-Startup
    /// (SpadeEndpoints.StageKey)</summary>
    [BsonElement("stage")] public string Stage { get; set; } = "";
    /// <summary>the positions of a Pre-Startup entry</summary>
    [BsonElement("su")] public SpadeStage Su { get; set; } = new();
    /// <summary>the positions of a Post-Startup entry (after first loading); null on a Pre-Startup entry</summary>
    [BsonElement("pl")] public SpadeStage? Pl { get; set; }
    [BsonElement("links")] public List<SpadeLink> Links { get; set; } = new();
    /// <summary>where it is circled on the marked-up P&amp;ID; null = not located</summary>
    [BsonElement("mark"), BsonIgnoreIfNull] public SpadeMark? Mark { get; set; }
    [BsonElement("deleted")] public bool Deleted { get; set; }
    [BsonElement("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [BsonElement("createdBy")] public string CreatedBy { get; set; } = "";
}

/// <summary>Spades and Blinds tab: a comment (cm) or a change the app records itself (sys), on one item.</summary>
public class SpadeEvent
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
