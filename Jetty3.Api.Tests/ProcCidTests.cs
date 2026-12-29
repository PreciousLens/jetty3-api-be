using Jetty3.Api.Data;
using MongoDB.Bson;

namespace Jetty3.Api.Tests;

/// <summary>A procedure or run comment saved without a client id leaves the field out, so the unique indexes on it (which skip
/// documents without the field) don't make the second one clash. Found end to end: a deviation answer, a hold or a resume
/// each add a system note with no client id, and the second in a run failed.</summary>
public class ProcCidTests
{
    [Fact]
    public void A_comment_without_a_client_id_saves_no_cid() =>
        Assert.False(new ProcCommentDoc { Text = "Deviation accepted" }.ToBsonDocument().Contains("cid"));

    [Fact]
    public void A_comment_with_a_client_id_keeps_it() =>
        Assert.Equal("c1", new ProcCommentDoc { Cid = "c1" }.ToBsonDocument()["cid"].AsString);

    [Fact]
    public void A_procedure_without_a_client_id_saves_no_cid() =>
        Assert.False(new Procedure { Title = "x" }.ToBsonDocument().Contains("cid"));

    [Fact]
    public void Read_back_without_the_field_it_is_empty() =>
        Assert.Equal("", MongoDB.Bson.Serialization.BsonSerializer.Deserialize<ProcCommentDoc>(new ProcCommentDoc { Text = "x" }.ToBsonDocument()).Cid);
}
