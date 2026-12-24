global using System;
global using System.Collections.Concurrent;
global using System.Collections.Generic;
global using System.Diagnostics;
global using System.IO;
global using System.Linq;
global using System.Numerics;
global using System.Reflection;
global using System.Text;
global using System.Text.RegularExpressions;
global using System.Threading;
global using System.Threading.Tasks;

global using Dalamud.Bindings.ImGui;
global using Dalamud.Configuration;
global using Dalamud.Game.Addon.Lifecycle;
global using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
global using Dalamud.Game.ClientState.Conditions;
global using Dalamud.Game.ClientState.Keys;
global using Dalamud.Game.ClientState.Objects;
global using Dalamud.Game.Command;
global using Dalamud.Interface;
global using Dalamud.Interface.ImGuiFileDialog;
global using Dalamud.Interface.ManagedFontAtlas;
global using Dalamud.Interface.Windowing;
global using Dalamud.IoC;
global using Dalamud.Plugin;
global using Dalamud.Plugin.Services;

global using ECommons;
global using ECommons.Automation;
global using ECommons.UIHelpers.AddonMasterImplementations;

global using FFXIVClientStructs.FFXIV.Client.Game;
global using FFXIVClientStructs.FFXIV.Client.Game.Control;
global using FFXIVClientStructs.FFXIV.Client.Game.Object;
global using FFXIVClientStructs.FFXIV.Client.UI;
global using FFXIVClientStructs.FFXIV.Component.GUI;
