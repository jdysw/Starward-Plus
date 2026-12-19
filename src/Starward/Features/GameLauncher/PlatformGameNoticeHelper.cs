using Microsoft.Extensions.Logging;
using Starward.Core;
using Starward.Core.HoYoPlay;
using Starward.Platforms;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.Features.GameLauncher;

internal static class PlatformGameNoticeHelper
{
    private static readonly object SeenLock = new();
    private static Dictionary<string, string>? _seenCache;

    public static bool IsSupportedThirdPartyGame(GameBiz biz)
    {
        return biz.Value switch
        {
            PlatformIds.BizWuwaCN
                or PlatformIds.BizWuwaGlobal
                or PlatformIds.BizArknightsCN
                or PlatformIds.BizEndfieldCN
                or PlatformIds.BizEndfieldGlobal
                or PlatformIds.BizNevernessCN
                or PlatformIds.BizSilverPalaceCN
                or PlatformIds.BizAzurPromiliaCN => true,
            _ => false,
        };
    }

    public static string GetDisplayName(GameBiz biz)
    {
        return biz.Value switch
        {
            PlatformIds.BizWuwaCN => "鸣潮",
            PlatformIds.BizWuwaGlobal => "Wuthering Waves",
            PlatformIds.BizArknightsCN => "明日方舟",
            PlatformIds.BizEndfieldCN => "明日方舟：终末地",
            PlatformIds.BizEndfieldGlobal => "Arknights: Endfield",
            PlatformIds.BizNevernessCN => "异环",
            PlatformIds.BizSilverPalaceCN => "白银之城",
            PlatformIds.BizAzurPromiliaCN => "蓝色星原：旅谣",
            _ => biz.Value,
        };
    }

    private static string ResolveFallbackLink(GameContent? content)
    {
        if (content?.Posts is not null)
        {
            foreach (var post in content.Posts)
            {
                if (IsHttpUrl(post?.Link))
                {
                    return post!.Link;
                }
            }
        }
        if (content?.Banners is not null)
        {
            foreach (var banner in content.Banners)
            {
                if (IsHttpUrl(banner?.Image?.Link))
                {
                    return banner!.Image.Link;
                }
            }
        }
        return string.Empty;
    }

    private static bool IsHttpUrl(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    }

    public static bool HasUnreadNotice(GameBiz biz, GameContent? content)
    {
        string? signature = ComputePostsSignature(content);
        if (string.IsNullOrEmpty(signature))
        {
            return false;
        }
        lock (SeenLock)
        {
            var seen = LoadSeenMapNoLock();
            return !seen.TryGetValue(biz.Value, out string? lastSeen)
                || !string.Equals(lastSeen, signature, StringComparison.Ordinal);
        }
    }

    public static void MarkNoticeRead(GameBiz biz, GameContent? content, ILogger? logger = null)
    {
        string? signature = ComputePostsSignature(content);
        if (string.IsNullOrEmpty(signature))
        {
            return;
        }
        lock (SeenLock)
        {
            var seen = LoadSeenMapNoLock();
            if (seen.TryGetValue(biz.Value, out string? existing) && string.Equals(existing, signature, StringComparison.Ordinal))
            {
                return;
            }
            seen[biz.Value] = signature;
            SaveSeenMapNoLock(seen, logger);
        }
    }

    private static string? ComputePostsSignature(GameContent? content)
    {
        if (content?.Posts is null || content.Posts.Count == 0)
        {
            return null;
        }
        var sb = new StringBuilder();
        foreach (var post in content.Posts.Take(20))
        {
            sb.Append(post.Id).Append('|')
              .Append(post.Type).Append('|')
              .Append(post.Title).Append('|')
              .Append(post.Date).Append('|')
              .Append(post.Link).Append('\n');
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static string GetSeenFilePath()
    {
        string folder = AppConfig.UserDataFolder ?? AppContext.BaseDirectory;
        return Path.Combine(folder, "platform_notice_seen.json");
    }

    private static Dictionary<string, string> LoadSeenMapNoLock()
    {
        if (_seenCache is not null)
        {
            return _seenCache;
        }
        try
        {
            string path = GetSeenFilePath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                _seenCache = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new(StringComparer.OrdinalIgnoreCase);
                return _seenCache;
            }
        }
        catch { }
        _seenCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return _seenCache;
    }

    private static void SaveSeenMapNoLock(Dictionary<string, string> map, ILogger? logger)
    {
        try
        {
            string path = GetSeenFilePath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(map);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Failed to persist third-party notice seen state.");
        }
    }

    public static string BuildNoticeBoardHtml(GameBiz biz, GameContent? content, bool isDarkTheme)
    {
        string gameName = GetDisplayName(biz);
        string fallbackLink = ResolveFallbackLink(content);

        var banners = (content?.Banners ?? [])
            .Where(b => b?.Image is not null && IsHttpUrl(b.Image.Url))
            .Take(8)
            .Select(b => new
            {
                img = b.Image.Url,
                link = IsHttpUrl(b.Image.Link) ? b.Image.Link : fallbackLink,
            })
            .ToList();

        var posts = (content?.Posts ?? [])
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Title))
            .Select(p => new
            {
                id = p.Id ?? "",
                type = NormalizePostType(p.Type),
                typeLabel = GetPostTypeLabel(p.Type),
                title = p.Title.Trim(),
                date = p.Date?.Trim() ?? "",
                link = IsHttpUrl(p.Link) ? p.Link : fallbackLink,
            })
            .ToList();

        string bannersJson = JsonSerializer.Serialize(banners);
        string postsJson = JsonSerializer.Serialize(posts);
        string fallbackLinkJson = JsonSerializer.Serialize(fallbackLink);
        string titleHtml = WebUtility.HtmlEncode(gameName);
        string themeClass = isDarkTheme ? "theme-dark" : "theme-light";

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN" class="{{themeClass}}">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<title>{{titleHtml}} - 游戏公告</title>
<style>
  :root {
    --backdrop: rgba(0, 0, 0, 0.42);
    --surface: rgba(28, 30, 36, 0.94);
    --surface-elevated: rgba(42, 45, 54, 0.88);
    --surface-hover: rgba(62, 67, 80, 0.92);
    --border: rgba(255, 255, 255, 0.11);
    --text: #f3f5f8;
    --text-muted: #9aa3b2;
    --accent: #60cdff;
    --accent-soft: rgba(96, 205, 255, 0.16);
    --tag-act-bg: rgba(255, 185, 0, 0.18);
    --tag-act-fg: #ffd15c;
    --tag-ann-bg: rgba(96, 205, 255, 0.18);
    --tag-ann-fg: #7dd8ff;
    --tag-info-bg: rgba(168, 132, 255, 0.2);
    --tag-info-fg: #c9b3ff;
    --shadow: 0 24px 64px rgba(0, 0, 0, 0.55);
  }
  html.theme-light {
    --backdrop: rgba(0, 0, 0, 0.28);
    --surface: rgba(249, 250, 252, 0.96);
    --surface-elevated: rgba(255, 255, 255, 0.95);
    --surface-hover: rgba(235, 240, 248, 0.98);
    --border: rgba(15, 23, 42, 0.10);
    --text: #141821;
    --text-muted: #5c6576;
    --accent: #0067c0;
    --accent-soft: rgba(0, 103, 192, 0.12);
    --tag-act-bg: rgba(217, 119, 6, 0.14);
    --tag-act-fg: #b45309;
    --tag-ann-bg: rgba(0, 103, 192, 0.12);
    --tag-ann-fg: #0067c0;
    --tag-info-bg: rgba(124, 58, 237, 0.12);
    --tag-info-fg: #6d28d9;
    --shadow: 0 20px 56px rgba(15, 23, 42, 0.24);
  }
  * { box-sizing: border-box; user-select: none; }
  html, body {
    margin: 0;
    padding: 0;
    width: 100%;
    height: 100%;
    overflow: hidden;
    background: transparent;
    font-family: "Segoe UI Variable", "Segoe UI", "Microsoft YaHei UI", sans-serif;
    color: var(--text);
  }
  .backdrop {
    width: 100%;
    height: 100%;
    display: flex;
    align-items: center;
    justify-content: center;
    background: var(--backdrop);
    padding: 28px;
  }
  .modal {
    width: min(1020px, 90vw);
    height: min(680px, 86vh);
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 14px;
    box-shadow: var(--shadow);
    display: flex;
    flex-direction: column;
    overflow: hidden;
    backdrop-filter: blur(20px);
    animation: popIn 160ms ease-out;
  }
  @keyframes popIn {
    from { opacity: 0; transform: scale(0.97) translateY(6px); }
    to { opacity: 1; transform: scale(1) translateY(0); }
  }
  .header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 16px 20px 12px 22px;
    border-bottom: 1px solid var(--border);
    gap: 12px;
  }
  .title-group {
    display: flex;
    align-items: center;
    gap: 10px;
    min-width: 0;
  }
  .title {
    font-size: 18px;
    font-weight: 600;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .badge {
    font-size: 12px;
    font-weight: 600;
    padding: 2px 8px;
    border-radius: 999px;
    background: var(--accent-soft);
    color: var(--accent);
    white-space: nowrap;
  }
  .header-actions {
    display: flex;
    align-items: center;
    gap: 8px;
    flex-shrink: 0;
  }
  .btn {
    border: 1px solid var(--border);
    background: var(--surface-elevated);
    color: var(--text);
    border-radius: 8px;
    padding: 6px 12px;
    font-size: 13px;
    cursor: pointer;
    display: inline-flex;
    align-items: center;
    gap: 6px;
    transition: background 120ms ease, border-color 120ms ease;
  }
  .btn:hover {
    background: var(--surface-hover);
    border-color: var(--accent);
  }
  .btn-icon {
    width: 32px;
    height: 32px;
    padding: 0;
    justify-content: center;
    font-size: 16px;
  }
  .tabs {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 10px 22px;
    border-bottom: 1px solid var(--border);
    flex-shrink: 0;
  }
  .tab {
    border: none;
    background: transparent;
    color: var(--text-muted);
    font-size: 13px;
    font-weight: 600;
    padding: 6px 12px;
    border-radius: 8px;
    cursor: pointer;
    transition: background 120ms ease, color 120ms ease;
  }
  .tab:hover {
    background: var(--surface-elevated);
    color: var(--text);
  }
  .tab.active {
    background: var(--accent-soft);
    color: var(--accent);
  }
  .content {
    flex: 1;
    overflow-y: auto;
    padding: 16px 22px 22px 22px;
    display: flex;
    flex-direction: column;
    gap: 16px;
  }
  .content::-webkit-scrollbar { width: 8px; }
  .content::-webkit-scrollbar-thumb { background: var(--border); border-radius: 4px; }
  .banners {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(260px, 1fr));
    gap: 12px;
  }
  .banner-card {
    position: relative;
    border-radius: 10px;
    overflow: hidden;
    aspect-ratio: 16 / 7.5;
    border: 1px solid var(--border);
    background: var(--surface-elevated);
    cursor: pointer;
  }
  .banner-card img {
    width: 100%;
    height: 100%;
    object-fit: cover;
    display: block;
    transition: transform 220ms ease;
  }
  .banner-card:hover img {
    transform: scale(1.03);
  }
  .post-list {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }
  .post-item {
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 12px 14px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-elevated);
    cursor: pointer;
    transition: background 120ms ease, border-color 120ms ease, transform 120ms ease;
  }
  .post-item:hover {
    background: var(--surface-hover);
    border-color: var(--accent);
    transform: translateY(-1px);
  }
  .post-tag {
    font-size: 12px;
    font-weight: 600;
    padding: 2px 8px;
    border-radius: 6px;
    flex-shrink: 0;
  }
  .post-tag.activity { background: var(--tag-act-bg); color: var(--tag-act-fg); }
  .post-tag.announce { background: var(--tag-ann-bg); color: var(--tag-ann-fg); }
  .post-tag.info { background: var(--tag-info-bg); color: var(--tag-info-fg); }
  .post-title {
    flex: 1;
    font-size: 14px;
    line-height: 1.45;
    color: var(--text);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .post-date {
    font-size: 12px;
    color: var(--text-muted);
    flex-shrink: 0;
    font-variant-numeric: tabular-nums;
  }
  .post-ext {
    border: none;
    background: transparent;
    color: var(--text-muted);
    width: 28px;
    height: 28px;
    border-radius: 6px;
    cursor: pointer;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    font-size: 14px;
    flex-shrink: 0;
  }
  .post-ext:hover {
    background: var(--accent-soft);
    color: var(--accent);
  }
  .empty {
    margin: auto;
    text-align: center;
    color: var(--text-muted);
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 12px;
    padding: 36px 16px;
  }
</style>
</head>
<body>
  <div class="backdrop" id="backdrop">
    <div class="modal" id="modal">
      <div class="header">
        <div class="title-group">
          <div class="title">{{titleHtml}}</div>
          <span class="badge">游戏公告</span>
        </div>
        <div class="header-actions">
          <button class="btn" id="btnRefresh" title="刷新最新公告">↻ 刷新</button>
          <button class="btn btn-icon" id="btnClose" title="关闭 (Esc)">✕</button>
        </div>
      </div>
      <div class="tabs" id="tabs"></div>
      <div class="content" id="content"></div>
    </div>
  </div>
<script>
  const BANNERS = {{bannersJson}};
  const POSTS = {{postsJson}};
  const FALLBACK_URL = {{fallbackLinkJson}};
  let activeTab = 'all';

  function postMsg(action, param) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(param !== undefined ? { action, param } : { action });
    }
  }

  document.getElementById('backdrop').addEventListener('click', (e) => {
    if (e.target === e.currentTarget) postMsg('close');
  });
  document.getElementById('btnClose').addEventListener('click', () => postMsg('close'));
  document.getElementById('btnRefresh').addEventListener('click', () => postMsg('refresh'));
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') postMsg('close');
  });

  function renderTabs() {
    const counts = { all: POSTS.length, activity: 0, announce: 0, info: 0 };
    for (const p of POSTS) {
      if (counts[p.type] !== undefined) counts[p.type]++;
    }
    const defs = [
      { key: 'all', label: '全部' },
      { key: 'activity', label: '活动' },
      { key: 'announce', label: '公告' },
      { key: 'info', label: '资讯' },
    ].filter(d => d.key === 'all' || counts[d.key] > 0);

    const tabsEl = document.getElementById('tabs');
    tabsEl.innerHTML = '';
    for (const d of defs) {
      const btn = document.createElement('button');
      btn.className = 'tab' + (activeTab === d.key ? ' active' : '');
      btn.textContent = `${d.label} (${counts[d.key]})`;
      btn.addEventListener('click', () => {
        activeTab = d.key;
        renderTabs();
        renderContent();
      });
      tabsEl.appendChild(btn);
    }
  }

  function renderContent() {
    const root = document.getElementById('content');
    root.innerHTML = '';

    if (activeTab === 'all' && BANNERS.length > 0) {
      const grid = document.createElement('div');
      grid.className = 'banners';
      for (const b of BANNERS) {
        const card = document.createElement('div');
        card.className = 'banner-card';
        const img = document.createElement('img');
        img.src = b.img;
        img.loading = 'lazy';
        card.appendChild(img);
        card.addEventListener('click', () => {
          if (b.link) postMsg('open', b.link);
        });
        grid.appendChild(card);
      }
      root.appendChild(grid);
    }

    const filtered = activeTab === 'all' ? POSTS : POSTS.filter(p => p.type === activeTab);
    if (filtered.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'empty';
      empty.innerHTML = '<div>暂无可显示的公告内容</div>';
      if (FALLBACK_URL) {
        const openBtn = document.createElement('button');
        openBtn.className = 'btn';
        openBtn.textContent = '打开官方页面';
        openBtn.addEventListener('click', () => postMsg('open', FALLBACK_URL));
        empty.appendChild(openBtn);
      }
      root.appendChild(empty);
      return;
    }

    const list = document.createElement('div');
    list.className = 'post-list';
    for (const p of filtered) {
      const row = document.createElement('div');
      row.className = 'post-item';

      const tag = document.createElement('span');
      tag.className = 'post-tag ' + p.type;
      tag.textContent = p.typeLabel;
      row.appendChild(tag);

      const title = document.createElement('div');
      title.className = 'post-title';
      title.textContent = p.title;
      title.title = p.title;
      row.appendChild(title);

      if (p.date) {
        const date = document.createElement('span');
        date.className = 'post-date';
        date.textContent = p.date;
        row.appendChild(date);
      }

      if (p.link) {
        const ext = document.createElement('button');
        ext.className = 'post-ext';
        ext.textContent = '↗';
        ext.title = '在默认浏览器中打开';
        ext.addEventListener('click', (e) => {
          e.stopPropagation();
          postMsg('url', p.link);
        });
        row.appendChild(ext);
      }

      row.addEventListener('click', () => {
        if (p.link) postMsg('open', p.link);
      });
      list.appendChild(row);
    }
    root.appendChild(list);
  }

  renderTabs();
  renderContent();
</script>
</body>
</html>
""";
    }

    /// <summary>
    /// Injected into official third-party announcement web pages loaded inside GameNoticeWindow
    /// so users always have Back / Open in Browser / Close controls and Escape key support.
    /// </summary>
    public const string ReaderOverlayScript = """
(() => {
  if (!location || (location.protocol !== 'http:' && location.protocol !== 'https:')) return;
  const post = (action, param) => {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(param !== undefined ? { action, param } : { action });
      }
    } catch {}
  };
  window.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') {
      e.preventDefault();
      post('back');
    }
  }, true);
  function ensureToolbar() {
    if (!document.body || document.getElementById('starward-notice-toolbar')) return;
    const bar = document.createElement('div');
    bar.id = 'starward-notice-toolbar';
    Object.assign(bar.style, {
      position: 'fixed',
      top: '14px',
      right: '16px',
      zIndex: '2147483647',
      display: 'flex',
      alignItems: 'center',
      gap: '6px',
      padding: '6px 8px',
      borderRadius: '999px',
      background: 'rgba(20, 22, 28, 0.86)',
      border: '1px solid rgba(255, 255, 255, 0.18)',
      boxShadow: '0 8px 24px rgba(0, 0, 0, 0.35)',
      backdropFilter: 'blur(12px)',
      fontFamily: '"Segoe UI", "Microsoft YaHei UI", sans-serif',
      fontSize: '12px',
      color: '#ffffff'
    });
    const mkBtn = (label, title, onClick) => {
      const b = document.createElement('button');
      b.type = 'button';
      b.textContent = label;
      b.title = title;
      Object.assign(b.style, {
        border: 'none',
        background: 'rgba(255, 255, 255, 0.10)',
        color: '#ffffff',
        borderRadius: '999px',
        padding: '5px 10px',
        cursor: 'pointer',
        fontSize: '12px',
        lineHeight: '1.2'
      });
      b.onmouseenter = () => { b.style.background = 'rgba(96, 205, 255, 0.32)'; };
      b.onmouseleave = () => { b.style.background = 'rgba(255, 255, 255, 0.10)'; };
      b.onclick = onClick;
      return b;
    };
    bar.appendChild(mkBtn('← 公告列表', '返回公告列表 (Esc)', () => post('back')));
    bar.appendChild(mkBtn('↗ 浏览器', '在默认浏览器中打开当前页面', () => post('url', location.href)));
    bar.appendChild(mkBtn('✕', '关闭公告窗口', () => post('close')));
    document.body.appendChild(bar);
  }
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', ensureToolbar, { once: true });
  } else {
    ensureToolbar();
  }
  setInterval(ensureToolbar, 1000);
})();
""";

    private static string NormalizePostType(string? type)
    {
        return type switch
        {
            GamePostType.POST_TYPE_ACTIVITY => "activity",
            GamePostType.POST_TYPE_ANNOUNCE => "announce",
            _ => "info",
        };
    }

    private static string GetPostTypeLabel(string? type)
    {
        return type switch
        {
            GamePostType.POST_TYPE_ACTIVITY => "活动",
            GamePostType.POST_TYPE_ANNOUNCE => "公告",
            _ => "资讯",
        };
    }
}
