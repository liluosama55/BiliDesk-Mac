namespace BiliDesk.Models;

public sealed class DynamicUpEntry
{
    public long Mid { get; set; }
    public string Name { get; set; } = "";
    public string Face { get; set; } = "";
    public bool HasUpdate { get; set; }
    public int UnreadCount { get; set; }
    public string LatestTimeText { get; set; } = "";
    public string LatestId { get; set; } = "";
}

public sealed class DynamicLiveUser
{
    public long Mid { get; set; }
    public long RoomId { get; set; }
    public string Name { get; set; } = "";
    public string Face { get; set; } = "";
    public string Title { get; set; } = "";
}

public sealed class DynamicLiveCard
{
    public long RoomId { get; set; }
    public string Title { get; set; } = "";
    public string Cover { get; set; } = "";
    public string AreaName { get; set; } = "";
    public string WatchedText { get; set; } = "";
    public bool IsLive { get; set; } = true;
    public string JumpUrl { get; set; } = "";
}

public sealed class DynamicPost
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public long AuthorMid { get; set; }
    public string AuthorName { get; set; } = "";
    public string AuthorFace { get; set; } = "";
    public string PubTime { get; set; } = "";
    public string PubAction { get; set; } = "";
    public string Text { get; set; } = "";
    public string Title { get; set; } = "";
    public string JumpUrl { get; set; } = "";
    public VideoItem? Video { get; set; }
    public DynamicLiveCard? Live { get; set; }
    public List<string> Pictures { get; set; } = new();
    public DynamicPost? Origin { get; set; }
    public long ForwardCount { get; set; }
    public long CommentCount { get; set; }
    public long LikeCount { get; set; }
    public bool Liked { get; set; }
    public string CommentIdStr { get; set; } = "";
    public int CommentType { get; set; }

    public long CommentOid
        => long.TryParse(CommentIdStr, out var v) && v > 0 ? v
         : (Video?.Aid > 0 ? Video.Aid
         : (long.TryParse(Id, out var d) ? d : 0));

    public int EffectiveCommentType
        => CommentType > 0 ? CommentType
         : (Video?.Aid > 0 ? 1 : 17);
}
