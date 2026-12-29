using System;
using System.Collections.Generic;
using UnityEngine;

namespace PFAFFO.EbiFetch.Services;

/// <summary>
/// Minimal Unity IMGUI overlay showing startup sync progress, a restart-required modal when
/// DLLs/patchers change, and brief toast notifications when optional mods are toggled in F12.
/// </summary>
internal sealed class SyncOverlay
{
    private const int RestartWindowId = 0xEB1F01;
    private Rect _restartRect = new Rect(0, 0, 580, 380);
    private Vector2 _restartScroll;
    private bool _rectCentered;
    private GUIStyle? _centeredBannerStyle;

    public bool IsSyncing { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public bool ShowRestartModal { get; set; }
    public string RestartSummary { get; set; } = string.Empty;
    public List<string> RestartFiles { get; set; } = new List<string>();

    private readonly object _toastLock = new object();
    private string _toastText = string.Empty;
    private DateTime _toastExpiresAtUtc = DateTime.MinValue;

    private readonly object _bannerLock = new object();
    private string _bannerResultText = string.Empty;
    private Color _bannerResultColor = Color.white;
    private DateTime _bannerResultExpiresAtUtc = DateTime.MinValue;

    public void ShowBannerResult(string message, Color textColor, float durationSeconds = 5.5f)
    {
        lock (_bannerLock)
        {
            _bannerResultText = message ?? string.Empty;
            _bannerResultColor = textColor;
            _bannerResultExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(0.5f, durationSeconds));
        }
    }

    public void ShowToast(string message, float durationSeconds = 6f)
    {
        lock (_toastLock)
        {
            _toastText = message ?? string.Empty;
            _toastExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(0.5f, durationSeconds));
        }
    }

    public void Draw()
    {
        _centeredBannerStyle ??= new GUIStyle(GUI.skin.label)
        {
            alignment = TextAnchor.MiddleCenter,
            wordWrap = false,
            clipping = TextClipping.Clip
        };

        if (IsSyncing && !string.IsNullOrEmpty(StatusText))
        {
            float width = Mathf.Min(560f, Screen.width - 40f);
            var banner = new Rect((Screen.width - width) * 0.5f, 18f, width, 44f);
            GUI.Box(banner, string.Empty);
            GUI.Label(new Rect(banner.x + 12f, banner.y, banner.width - 24f, banner.height), $"EbiFetch: {StatusText}", _centeredBannerStyle);
        }
        else
        {
            string? resultText = null;
            Color resultColor = Color.white;
            lock (_bannerLock)
            {
                if (!string.IsNullOrEmpty(_bannerResultText) && DateTime.UtcNow < _bannerResultExpiresAtUtc)
                {
                    resultText = _bannerResultText;
                    resultColor = _bannerResultColor;
                }
            }

            if (!string.IsNullOrEmpty(resultText))
            {
                float width = Mathf.Min(600f, Screen.width - 40f);
                var banner = new Rect((Screen.width - width) * 0.5f, 18f, width, 44f);
                GUI.Box(banner, string.Empty);
                Color prevColor = GUI.contentColor;
                GUI.contentColor = resultColor;
                GUI.Label(new Rect(banner.x + 12f, banner.y, banner.width - 24f, banner.height), $"EbiFetch: {resultText}", _centeredBannerStyle);
                GUI.contentColor = prevColor;
            }
        }

        if (ShowRestartModal)
        {
            if (!_rectCentered)
            {
                _restartRect.width = Mathf.Min(580f, Screen.width - 40f);
                _restartRect.height = Mathf.Min(380f, Screen.height - 40f);
                _restartRect.x = (Screen.width - _restartRect.width) * 0.5f;
                _restartRect.y = (Screen.height - _restartRect.height) * 0.5f;
                _rectCentered = true;
            }

            _restartRect = GUI.Window(RestartWindowId, _restartRect, (GUI.WindowFunction)DrawRestartWindow, "EbiFetch — Restart Required");
        }

        string? activeToast = null;
        lock (_toastLock)
        {
            if (!string.IsNullOrEmpty(_toastText) && DateTime.UtcNow < _toastExpiresAtUtc)
            {
                activeToast = _toastText;
            }
        }

        if (!string.IsNullOrEmpty(activeToast))
        {
            float width = Mathf.Min(480f, Screen.width - 40f);
            var toast = new Rect(Screen.width - width - 20f, Screen.height - 64f, width, 44f);
            GUI.Box(toast, string.Empty);
            GUI.Label(new Rect(toast.x + 12f, toast.y + 10f, toast.width - 24f, 26f), activeToast);
        }
    }

    private void DrawRestartWindow(int id)
    {
        GUILayout.Space(6);
        GUILayout.Label(
            "EbiFetch added, updated, or removed plugin/patcher DLLs during startup sync.\n" +
            "Exit and restart SPT so BepInEx loads the updated mods cleanly.");

        if (!string.IsNullOrEmpty(RestartSummary))
        {
            GUILayout.Space(4);
            GUILayout.Label(RestartSummary);
        }

        if (RestartFiles.Count > 0)
        {
            GUILayout.Space(6);
            _restartScroll = GUILayout.BeginScrollView(_restartScroll, GUILayout.ExpandHeight(true));
            for (int i = 0; i < RestartFiles.Count; i++)
            {
                GUILayout.Label($"  • {RestartFiles[i]}");
            }
            GUILayout.EndScrollView();
        }
        else
        {
            GUILayout.FlexibleSpace();
        }

        GUILayout.Space(8);
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Exit SPT Now", GUILayout.Height(30)))
        {
            Application.Quit();
        }
        if (GUILayout.Button("Dismiss", GUILayout.Height(30)))
        {
            ShowRestartModal = false;
        }
        GUILayout.EndHorizontal();
        GUILayout.Space(4);
        GUI.DragWindow(new Rect(0, 0, 10000, 24));
    }
}
