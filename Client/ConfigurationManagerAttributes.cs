using System;
using BepInEx.Configuration;

namespace PFAFFO.EbiFetch;

/// <summary>
/// Attributes read by BepInEx ConfigurationManager (F12).
/// Must remain public fields (not properties), because ConfigurationManager inspects them via GetFields().
/// </summary>
internal sealed class ConfigurationManagerAttributes
{
    public bool? Browsable;
    public string? Category;
    public object? DefaultValue;
    public bool? HideDefaultButton;
    public bool? HideSettingName;
    public string? Description;
    public string? DispName;
    public int? Order;
    public bool? ReadOnly;
    public bool? IsAdvanced;
    public Action<ConfigEntryBase>? CustomDrawer;
}
