using System.Globalization;

namespace BiliDesk.Helpers;

public static class GreetingPolicy
{
    private static readonly string[][] Greetings =
    [
        ["早上好，今天也要元气满格！", "早安，早餐配点什么视频？", "早呀，太阳打卡啦！", "早安，弹幕比闹钟温柔吧？", "早呀，伸个懒腰再开播！", "早安，今天的快乐已刷新！", "早上好，来个视频醒醒脑？"],
        ["中午好，开饭也开播！", "午安，下饭视频就位！", "中午好，今天加个鸡腿？", "午安，给大脑放个小假！", "中午啦，先吃饭再追番！", "午安，快乐也要续碗！", "中午好，午休倒计时开始！"],
        ["下午好，来杯灵感特调？", "下午啦，摸鱼五分钟？", "下午好，茶点配新番！", "下午好，打个哈欠充充电！", "下午啦，起身活动一下吧！", "下午好，快乐进度过半！", "下午好，来点笑料提神？"],
        ["晚上好，今天辛苦啦！", "晚上好，沙发已经留座！", "晚上啦，追番时间到！", "晚上好，今晚看点啥？", "晚上啦，给烦恼按个暂停！", "晚上好，快乐夜场开幕！", "晚上好，月亮也来围观了！"],
        ["夜深啦，别忘了休息！", "深夜好，月亮还没下班？", "夜深啦，枕头在等你！", "深夜好，记得调低亮度！", "夜深啦，做个好梦吧！", "深夜好，给眼睛放个假！", "夜深啦，剩下的明天看？"]
    ];
    private static readonly int[] Last = [-1, -1, -1, -1, -1];

    public static string GetGreeting(string? nickname = null, DateTime? now = null)
    {
        int slot = (now ?? DateTime.Now).Hour switch
        {
            >= 5 and <= 10 => 0,
            >= 11 and <= 13 => 1,
            >= 14 and <= 17 => 2,
            >= 18 and <= 22 => 3,
            _ => 4
        };
        var choices = Greetings[slot];
        int index;
        lock (Last)
        {
            do index = Random.Shared.Next(choices.Length); while (index == Last[slot]);
            Last[slot] = index;
        }
        if (string.IsNullOrWhiteSpace(nickname)) return choices[index];
        var name = new StringInfo(nickname.Trim());
        var display = name.LengthInTextElements > 10 ? name.SubstringByTextElements(0, 10) + "…" : name.String;
        return $"{display}，{choices[index]}";
    }
}
