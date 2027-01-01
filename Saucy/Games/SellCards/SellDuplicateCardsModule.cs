using Dalamud;
using ECommons.Automation;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Saucy.Framework;
using Saucy.IPC;
using System;
using System.Linq;
using static ECommons.GenericHelpers;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace Saucy.SellCards;

/// <summary>重複幻卡一覽：列出背包與陸行鳥鞍囊裡多出來的幻卡、標出牌組用卡，並可選擇由插件點選遊戲「幻卡回收」視窗的某一列。</summary>
/// <remarks>
/// 契約（使用者裁定）：送出鈕是選項、預設關；按一下只送一張，沒有迴圈、沒有重試、沒有接手鏈；
/// 回收確認框（ShopCardDialog）只看它在不在，張數與「回收」一律由使用者自己按。
/// 刻意不做：往原生視窗注入按鈕、自動確認、發封包遠端開窗（封包偽造紅線）。
/// </remarks>
public sealed unsafe partial class SellDuplicateCardsModule : Module
{
    private const string AddonName = "TripleTriadCoinExchange";
    private const string ConfirmAddonName = "ShopCardDialog";
    private const int RefreshIntervalMs = 500;
    private const int ConfirmWaitMs = 5000;

    // 視窗代理人的欄位：列資料（每筆開頭是道具編號）、列號 → 資料序號的排序表、總列數。
    private const int AgentRowsOffset = 0x68;
    private const int AgentOrderOffset = 0x70;
    private const int AgentRowCountOffset = 0x78;
    private const int AgentRowSize = 0x98;

    private readonly SellCardInventory inventory = new();
    private SellWindow? window;
    private bool windowOpen;
    private bool confirmOpen;
    private long lastRefreshTick = long.MinValue;

    /// <summary>使用者剛按了送出的道具編號；下一幀取用一次就清掉。0＝沒有。</summary>
    private uint pendingItemId;

    /// <summary>已送出、正在等確認框的卡名；null＝沒在等。</summary>
    private string? awaitingConfirm;
    private long awaitingConfirmUntil;

    private string lastResult = string.Empty;
    private bool lastResultIsProblem;

    public override string Name => "Sell Cards";

    /// <summary>給設定面板顯示的最近狀態。</summary>
    public string LastAction => lastResult.Length > 0 ? lastResult
        : windowOpen ? "「幻卡回收」視窗開著" : "「幻卡回收」視窗沒有開";

    public override void Enable()
    {
        Svc.PluginInterface.UiBuilder.Draw += DrawOverlay;
        SubscribeUpdate(OnUpdate);
    }

    public override void Disable()
    {
        Svc.PluginInterface.UiBuilder.Draw -= DrawOverlay;
        UnsubscribeUpdate();
        inventory.Clear();
        window = null;
        windowOpen = false;
        confirmOpen = false;
        lastRefreshTick = long.MinValue;
        pendingItemId = 0;
        awaitingConfirm = null;
        lastResult = string.Empty;
    }

    private void OnUpdate(IFramework framework)
    {
        if (pendingItemId != 0)
        {
            var itemId = pendingItemId;
            pendingItemId = 0;
            SendOne(itemId);
        }

        if (awaitingConfirm == null)
        {
            return;
        }

        if (IsConfirmOpen())
        {
            SetResult($"已叫出「{awaitingConfirm}」的回收確認框，請自己選張數並按下「回收」", false);
            awaitingConfirm = null;
        }
        else if (Environment.TickCount64 >= awaitingConfirmUntil)
        {
            SetResult($"送出「{awaitingConfirm}」後遊戲沒有跳出回收確認框，沒有回收任何卡", true);
            awaitingConfirm = null;
        }
    }

    /// <summary>送出一張：全部條件在這一幀重新讀過再判斷一次；任何一項不成立就不送，也不重試。</summary>
    private void SendOne(uint itemId)
    {
        Refresh(force: true);
        var card = inventory.Cards.Find(x => x.ItemId == itemId);
        if (card == null)
        {
            SetResult("背包裡找不到這張卡，沒有送出", true);
            return;
        }

        var block = BlockFor(card);
        if (block != SellBlock.None)
        {
            SetResult($"沒有送出「{card.Name}」：{SellCardGate.Describe(block, KeepAtLeast)}", true);
            return;
        }

        // YesAlready 有一項會把張數拉滿並直接按「回收」；問不到它會不會按就不送。
        if (!YesAlready.TryPauseShopCardDialog(ConfirmWaitMs))
        {
            SetResult($"沒有送出「{card.Name}」：無法請 YesAlready 先別按回收確認框", true);
            return;
        }

        var addon = GetExchangeAddon();
        var target = window!.Rows.First(x => x.ItemId == itemId);
        var row = target.Index;
        var check = addon == null ? SellTargetCheck.AgentUnreadable : CheckTarget(addon, window.Total, target);
        if (check != SellTargetCheck.Match)
        {
            SetResult($"沒有送出「{card.Name}」：遊戲內部的清單和視窗對不上，可能正在更新，請再按一次。" +
                      "一直這樣就是遊戲改版後還沒支援，請在遊戲視窗自己點", true);
            return;
        }

        if (!AddonPressGuard.TryBeginPress(AddonName, addon, $"row|{row}", AddonPressGuard.RoutineRePressEscapeFrames))
        {
            SetResult($"沒有送出「{card.Name}」：剛剛才按過同一列，請稍後再按一次", true);
            return;
        }

        Log($"送出「{card.Name}」（道具 {itemId}、清單第 {row + 1} 列、背包 {card.Bag} 張、至少保留 {KeepAtLeast}）");
        // 第二個值＝清單列號，與在遊戲視窗點那一列相同；遊戲端不檢查範圍，所以前面一定要先驗列號。
        Callback.Fire(addon, true, 0, (uint)row, 0);
        awaitingConfirm = card.Name;
        awaitingConfirmUntil = Environment.TickCount64 + ConfirmWaitMs;
        SetResult($"已送出「{card.Name}」，等遊戲跳出回收確認框", false);
    }

    private void SetResult(string text, bool problem)
    {
        lastResult = text;
        lastResultIsProblem = problem;
        Log(text);
    }

    private static int KeepAtLeast => Math.Clamp(C.SellCardsKeepAtLeast, 0, Configuration.SellCardsMaxKeepAtLeast);

    private SellBlock BlockFor(SellCard card) => SellCardGate.Evaluate(new SellGateInput(
        OptionEnabled: C.SellCardsSendButton,
        WindowOpen: windowOpen,
        Busy: confirmOpen || pendingItemId != 0 || awaitingConfirm != null,
        BagReadable: inventory.BagReadable,
        DecksReadable: inventory.DecksReadable,
        WindowReadable: window != null,
        Listed: window?.Rows.Exists(x => x.ItemId == card.ItemId) == true,
        InDeck: !string.IsNullOrEmpty(card.Decks),
        Held: card.Bag,
        KeepAtLeast: KeepAtLeast));

    private void Refresh(bool force = false)
    {
        var addon = GetExchangeAddon();
        windowOpen = addon != null;
        confirmOpen = IsConfirmOpen();

        var now = Environment.TickCount64;
        if (!force && lastRefreshTick != long.MinValue && now - lastRefreshTick < RefreshIntervalMs)
        {
            return;
        }

        lastRefreshTick = now;
        inventory.Scan();
        window = addon == null ? null : ReadWindow(addon);
    }

    private static SellWindow? ReadWindow(AtkUnitBase* addon)
    {
        var values = addon->AtkValues;
        return values == null ? null : SellWindowLayout.Parse(addon->AtkValuesCount,
            i => values[i].Type == ValueType.UInt ? values[i].UInt : null);
    }

    /// <summary>核對視窗那一列與代理人的清單。一律用 SafeMemory 讀：欄位搬家時讀到的假指標只會讀取失敗，不會讓遊戲崩潰。</summary>
    private SellTargetCheck CheckTarget(AtkUnitBase* addon, uint windowTotal, SellWindowRow target)
    {
        var module = AgentModule.Instance();
        var agent = module == null ? null : module->GetAgentByInternalId(AgentId.TripleTriadCoinExchange);
        if (agent == null || !agent->IsAgentActive() || agent->AddonId != addon->Id)
        {
            Log("核對清單：視窗代理人不在或不是這個視窗");
            return SellTargetCheck.AgentUnreadable;
        }

        var at = (nint)agent;
        var agentTotal = ReadUInt(at + AgentRowCountOffset);
        var check = SellTargetGate.Verify(windowTotal, target, agentTotal,
            index => SafeMemory.Read<nint>(at + AgentOrderOffset, out var order) && order != 0
                ? ReadUInt(order + (nint)index * sizeof(uint)) : null,
            entry => SafeMemory.Read<nint>(at + AgentRowsOffset, out var rows) && rows != 0
                ? ReadUInt(rows + (nint)entry * AgentRowSize) : null);
        if (check != SellTargetCheck.Match)
        {
            Log($"核對清單不符（{check}）：視窗總列數 {windowTotal}、代理人總列數 {agentTotal?.ToString() ?? "?"}、" +
                $"列號 {target.Index}、道具 {target.ItemId}");
        }

        return check;
    }

    private static uint? ReadUInt(nint address) => SafeMemory.Read<uint>(address, out var value) ? value : null;

    private static bool IsConfirmOpen()
    {
        var addon = (AtkUnitBase*)Svc.GameGui.GetAddonByName(ConfirmAddonName).Address;
        return addon != null && addon->IsVisible;
    }

    private static AtkUnitBase* GetExchangeAddon()
    {
        var addon = (AtkUnitBase*)Svc.GameGui.GetAddonByName(AddonName).Address;
        return IsAddonReady(addon) ? addon : null;
    }
}
