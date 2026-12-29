using Jetty3.Api.Data;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace Jetty3.Api.Tests;

/// <summary>Section 5, gap 4: a bullet read from a document keeps its level (a sub-bullet is 1), so the Overview shows it
/// nested. Blocks saved before the level existed, and blocks that aren't sub-bullets, store no level.</summary>
public class ProcBlockLevelTests
{
    [Fact]
    public void A_sub_bullet_keeps_its_level() =>
        Assert.Equal(1, BsonSerializer.Deserialize<ProcBlockDoc>(new ProcBlockDoc { T = "li", Text = "Low oil level", Lv = 1 }.ToBsonDocument()).Lv);

    [Fact]
    public void A_bullet_at_the_first_level_saves_no_level() =>
        Assert.False(new ProcBlockDoc { T = "li", Text = "Loading mode" }.ToBsonDocument().Contains("lv"));

    [Fact]
    public void A_block_saved_before_levels_reads_as_level_0() =>
        Assert.Equal(0, BsonSerializer.Deserialize<ProcBlockDoc>(new BsonDocument { { "t", "li" }, { "text", "x" } }).Lv);
}
