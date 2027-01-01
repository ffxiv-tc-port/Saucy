using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using Saucy.TripleTriad;
using System;
using System.Collections.Generic;

namespace Saucy.SellCards;

/// <summary>身上的一種幻卡。</summary>
/// <param name="Saddlebag">鞍囊裡的張數；null＝鞍囊還沒載入，不知道。</param>
/// <param name="Decks">用到這張卡的牌組（例如「1、3」）；空字串＝沒有，null＝讀不到牌組。</param>
internal sealed record SellCard(uint ItemId, string Name, int Bag, int? Saddlebag, int Value, bool Recorded, string? Decks)
{
    public int Total => Bag + (Saddlebag ?? 0);
}

/// <summary>掃背包、陸行鳥鞍囊與牌組。只在主執行緒呼叫；指標只在當次呼叫內使用。</summary>
internal sealed unsafe class SellCardInventory
{
    /// <summary>九宮幻卡道具的 ItemAction 類型；Data[0]＝TripleTriadCard 列號。</summary>
    private const ushort TriadCardItemActionType = 3357;

    private const int DeckCount = 10;
    private const int CardsPerDeck = 5;

    private static readonly InventoryType[] PlayerBags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private static readonly InventoryType[] Saddlebags =
    [
        InventoryType.SaddleBag1, InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2
    ];

    private readonly record struct CardItem(ushort CardId, string Name, int Value);

    private Dictionary<uint, CardItem>? cardItems;

    public List<SellCard> Cards { get; } = [];

    /// <summary>四頁背包都讀到了。</summary>
    public bool BagReadable { get; private set; }

    public bool DecksReadable { get; private set; }

    /// <summary>false＝鞍囊還沒載入，裡面有幾張不知道。</summary>
    public bool SaddlebagLoaded { get; private set; }

    public void Clear()
    {
        Cards.Clear();
        BagReadable = false;
        DecksReadable = false;
        SaddlebagLoaded = false;
    }

    public void Scan()
    {
        Clear();
        if (!TriadMemoryReads.IsAvailable)
        {
            return;
        }

        var items = CardItems();
        if (items.Count == 0)
        {
            return;
        }

        var bag = new Dictionary<uint, int>();
        var saddle = new Dictionary<uint, int>();
        BagReadable = CountCards(PlayerBags, items, bag) == PlayerBags.Length;
        SaddlebagLoaded = CountCards(Saddlebags, items, saddle) > 0;
        var decks = ReadDecks();
        DecksReadable = decks != null;

        foreach (var (itemId, card) in items)
        {
            var inBag = bag.GetValueOrDefault(itemId);
            var inSaddle = saddle.GetValueOrDefault(itemId);
            if (inBag + inSaddle == 0)
            {
                continue;
            }

            Cards.Add(new SellCard(itemId, card.Name, inBag, SaddlebagLoaded ? inSaddle : null, card.Value,
                TriadMemoryReads.TryIsCardOwned(card.CardId),
                decks == null ? null : string.Join("、", decks.GetValueOrDefault(card.CardId, []))));
        }

        Cards.Sort(static (a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : a.ItemId.CompareTo(b.ItemId));
    }

    private Dictionary<uint, CardItem> CardItems()
    {
        if (cardItems != null)
        {
            return cardItems;
        }

        var residents = Svc.Data.GetExcelSheet<TripleTriadCardResident>();
        var result = new Dictionary<uint, CardItem>();
        foreach (var item in Svc.Data.GetExcelSheet<Item>())
        {
            if (item.ItemAction.ValueNullable is not { } action || action.Type != TriadCardItemActionType || action.Data[0] == 0)
            {
                continue;
            }

            var cardId = action.Data[0];
            result[item.RowId] = new CardItem(cardId, item.Name.ExtractText(), residents.GetRowOrDefault(cardId)?.SaleValue ?? 0);
        }

        Svc.Log.Information($"[SellCards] 幻卡道具對照表：{result.Count} 種");
        return cardItems = result;
    }

    /// <returns>讀到的容器數。</returns>
    private static int CountCards(InventoryType[] types, Dictionary<uint, CardItem> items, Dictionary<uint, int> counts)
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
        {
            return 0;
        }

        var loaded = 0;
        foreach (var type in types)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded || container->Items == null)
            {
                continue;
            }

            loaded++;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = &container->Items[i];
                if (items.ContainsKey(slot->ItemId))
                {
                    counts[slot->ItemId] = counts.GetValueOrDefault(slot->ItemId) + slot->Quantity;
                }
            }
        }

        return loaded;
    }

    /// <summary>卡片編號 → 用到它的牌組序號（從 1 起）；讀不到回 null。</summary>
    private static Dictionary<ushort, List<int>>? ReadDecks()
    {
        try
        {
            var module = GoldSaucerModule.Instance();
            if (module == null)
            {
                return null;
            }

            var result = new Dictionary<ushort, List<int>>();
            for (var d = 0; d < DeckCount; d++)
            {
                var deck = module->GetDeck(d);
                if (deck == null)
                {
                    return null;
                }

                for (var c = 0; c < CardsPerDeck; c++)
                {
                    var cardId = deck->Cards[c];
                    if (cardId == 0)
                    {
                        continue;
                    }

                    if (!result.TryGetValue(cardId, out var list))
                    {
                        result[cardId] = list = [];
                    }

                    if (!list.Contains(d + 1))
                    {
                        list.Add(d + 1);
                    }
                }
            }

            return result;
        }
        catch (InvalidOperationException ex)
        {
            // 遊戲改版後 GetDeck 的位址解不出來時會擲這個；當成讀不到。
            Svc.Log.Warning(ex, "[SellCards] 讀不到幻卡牌組");
            return null;
        }
    }
}
