using System;
using System.Collections.Generic;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

/// <summary>
/// 播放器音轨菜单的合并、文案格式化与音频路由状态文本规则（纯函数，可单测）。
/// </summary>
public static class AudioTrackMenuPolicy
{
    /// <summary>
    /// 合并同一视频内多次取流返回的音轨 id：去重、忽略非正数，
    /// 按音质档位从高到低排序（同档按 id 降序）。
    /// </summary>
    public static List<int> Merge(IReadOnlyList<int>? current, IReadOnlyList<int>? incoming)
    {
        var set = new HashSet<int>();
        if (current != null)
        {
            foreach (var id in current)
                if (id > 0) set.Add(id);
        }
        if (incoming != null)
        {
            foreach (var id in incoming)
                if (id > 0) set.Add(id);
        }

        var merged = new List<int>(set);
        merged.Sort((a, b) =>
        {
            var cmp = AudioPreference.LevelOf(b).CompareTo(AudioPreference.LevelOf(a));
            return cmp != 0 ? cmp : b.CompareTo(a);
        });
        return merged;
    }

    /// <summary>音轨弹层列表项文案。</summary>
    public static string MenuLabelOf(int audioId) => audioId switch
    {
        30251 => "Hi-Res 无损",
        30250 => "杜比全景声",
        30280 => "192K",
        30232 => "132K",
        30216 => "64K",
        > 0 => $"音轨 {audioId}",
        _ => "音轨",
    };

    /// <summary>控制栏音轨按钮文案。</summary>
    public static string ButtonLabelOf(int audioId) => audioId switch
    {
        30251 => "Hi-Res",
        30250 => "杜比全景声",
        30280 => "192K",
        30232 => "132K",
        30216 => "64K",
        > 0 => $"音轨 {audioId}",
        _ => "音轨",
    };

    /// <summary>
    /// 格式化音轨弹层底部展示的当前实际音频路由状态文本。
    /// 优先展示引擎给出的状态徽章（含降级说明），其次路由标识，最后底层 ao。
    /// </summary>
    public static string FormatRouteStatus(string? activeAudioRoute, string? audioRouteBadge, string? currentAo)
    {
        string raw;
        if (!string.IsNullOrWhiteSpace(audioRouteBadge))
        {
            raw = audioRouteBadge.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(activeAudioRoute))
        {
            raw = activeAudioRoute.Trim();
            if (string.Equals(raw, "Dolby Passthrough (WASAPI)", StringComparison.OrdinalIgnoreCase))
                raw = "WASAPI 独占直通";
        }
        else if (!string.IsNullOrWhiteSpace(currentAo))
        {
            var ao = currentAo.Trim();
            raw = string.Equals(ao, "xaudio2", StringComparison.OrdinalIgnoreCase)
                ? "XAudio2"
                : ao;
        }
        else
        {
            raw = "待初始化";
        }

        return $"当前路由：{raw}";
    }

    /// <summary>判断控制栏音轨按钮在当前片源与控制栏宽度档位下是否应显示。</summary>
    public static bool ShouldShowButton(bool isLive, bool isLocalPlayback, int audioTrackCount, bool controlBarCompact)
        => !isLive && !isLocalPlayback && audioTrackCount > 0 && !controlBarCompact;
}
