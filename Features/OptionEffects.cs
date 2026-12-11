using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Mortal.Core;
using Mortal.Story;
using UnityEngine;
using UnityEngine.UI;

namespace LegendOfMortalMod.Features
{
    // 顯示選項影響：劇情腳本載入時找出每個選項分支裡的 statmodifymanager 呼叫，選單出現時接在選項文字後面，
    // 例如「（心相 +3、龍湘 好感 +2、M40032（備註）= 1）」。只讀腳本文字，不執行；選項分支裡另一個判定之下的效果不一定
    // 發生，合在「可能：…」裡。
    // 寫法參考 Toufff/zhaohuo-system 的 LuaOptions（MIT），見 THIRD-PARTY-NOTICES.md
    internal static class OptionEffects
    {
        private const string Rise = "#A3B86C",
            Fall = "#CD594A";

        // 選單：local t = {}、t[N] = "KEY" 或 t[N] = V and "KEY" or "~鎖住的文字"、local c = choose(t)、if c == N then
        private static readonly Regex TableStart = new(@"^(?:local\s+)?(\w+)\s*=\s*\{\s*\}$");
        private static readonly Regex TableRow = new(@"^(\w+)\[(\d+)\]\s*=\s*(?:\w+\s+and\s+)?""([^""]*)""");
        private static readonly Regex Choose = new(@"^(?:local\s+)?(\w+)\s*=\s*choose\(\s*(\w+)\s*\)");
        private static readonly Regex Arm = new(@"^(?:else)?if\s+(\w+)\s*==\s*(\d+)\s+then$");
        private static readonly Regex Call = new(@"statmodifymanager\.(\w+)\(([^)]*)\)");

        // 會顯示的呼叫；AddStory、Mission 這類不算選項的效果
        private static readonly HashSet<string> Shown = new()
        {
            "Player",
            "SetPlayer",
            "Character",
            "SetCharacter",
            "AddBook",
            "RemoveBook",
            "AddMisc",
            "RemoveMisc",
            "AddSpecial",
            "RemoveSpecial",
            "AddTalent",
            "AddFlag",
            "SetFlag",
        };

        private sealed class Effect
        {
            public string Api,
                Key;
            public int Value;

            // 在選項分支裡的另一個判定之下，不一定發生
            public bool Maybe;

            // 「center」「mental」模式：遊戲依目前的值調整增減的量
            public bool About;
        }

        // 區塊：選單的 if（Var 是 choose 的變數）或其他的 if / for / function
        private sealed class Frame
        {
            public string Var;
            public int Arm;
        }

        // 最近幾段腳本的選項效果，以選項表裡的文字為鍵；選單可能是前一段腳本開的
        private static readonly List<Dictionary<string, List<Effect>>> Recent = new();
        private static bool _enabled;

        public static bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                    return;
                _enabled = value;
                // 選單已經開著時也馬上加上 / 拿掉
                foreach (NormalOptionButton row in UnityEngine.Object.FindObjectsOfType<NormalOptionButton>())
                    row.UpdateContent();
                foreach (BreakOptionButton row in UnityEngine.Object.FindObjectsOfType<BreakOptionButton>())
                    row.UpdateContent();
            }
        }

        public static void ScriptLoaded(string lua)
        {
            Dictionary<string, List<Effect>> options = Parse(lua ?? "");
            if (options.Count == 0)
                return;
            Recent.Insert(0, options);
            if (Recent.Count > 3)
                Recent.RemoveAt(Recent.Count - 1);
        }

        // 一行一行讀：遊戲產生的腳本一行一個敘述，區塊開頭和 end 各自一行
        private static Dictionary<string, List<Effect>> Parse(string lua)
        {
            Dictionary<string, List<Effect>> options = new();
            Dictionary<string, Dictionary<int, string>> tables = new();
            Dictionary<string, Dictionary<int, string>> choices = new();
            List<Frame> stack = new();
            foreach (string raw in lua.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("--"))
                    continue;
                Match match;
                if ((match = TableStart.Match(line)).Success)
                    tables[match.Groups[1].Value] = new Dictionary<int, string>();
                else if (
                    (match = TableRow.Match(line)).Success
                    && tables.TryGetValue(match.Groups[1].Value, out Dictionary<int, string> rows)
                )
                    rows[int.Parse(match.Groups[2].Value)] = match.Groups[3].Value;
                else if ((match = Choose.Match(line)).Success)
                    choices[match.Groups[1].Value] = tables.TryGetValue(
                        match.Groups[2].Value,
                        out Dictionary<int, string> table
                    )
                        ? table
                        : new Dictionary<int, string>();
                else if (line.StartsWith("elseif "))
                {
                    if (stack.Count > 0)
                    {
                        match = Arm.Match(line);
                        Frame top = stack[stack.Count - 1];
                        top.Arm =
                            match.Success && match.Groups[1].Value == top.Var ? int.Parse(match.Groups[2].Value) : 0;
                    }
                }
                else if (line.StartsWith("if "))
                {
                    match = Arm.Match(line);
                    bool menu = match.Success && choices.ContainsKey(match.Groups[1].Value);
                    stack.Add(
                        menu
                            ? new Frame { Var = match.Groups[1].Value, Arm = int.Parse(match.Groups[2].Value) }
                            : new Frame()
                    );
                }
                else if (line == "else")
                {
                    if (stack.Count > 0)
                        stack[stack.Count - 1].Arm = 0;
                }
                else if (line == "end" || line.StartsWith("end ") || line.StartsWith("until "))
                {
                    if (stack.Count > 0)
                        stack.RemoveAt(stack.Count - 1);
                }
                else if (
                    line.StartsWith("for ")
                    || line.StartsWith("while ")
                    || line == "repeat"
                    || Regex.IsMatch(line, @"^(local\s+)?function\b")
                )
                    stack.Add(new Frame());
                else
                {
                    foreach (Match call in Call.Matches(line))
                        Add(options, choices, stack, call);
                }
            }
            return options;
        }

        // 歸到最內層的選單分支；它和效果之間還有別的判定就算「可能」
        private static void Add(
            Dictionary<string, List<Effect>> options,
            Dictionary<string, Dictionary<int, string>> choices,
            List<Frame> stack,
            Match call
        )
        {
            string[] args = call.Groups[2].Value.Split(',').Select(arg => arg.Trim().Trim('"')).ToArray();
            string api = call.Groups[1].Value;
            if (!Shown.Contains(api) || args[0].Length == 0)
                return;
            int value = api.StartsWith("Remove") ? -1 : 0;
            if (value == 0 && (args.Length < 2 || !int.TryParse(args[1], out value)))
                return;
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                Frame frame = stack[i];
                if (frame.Var == null)
                    continue;
                if (frame.Arm <= 0 || !choices[frame.Var].TryGetValue(frame.Arm, out string key))
                    return;
                if (!options.TryGetValue(key, out List<Effect> effects))
                    options[key] = effects = new List<Effect>();
                effects.Add(
                    new Effect
                    {
                        Api = api,
                        Key = args[0],
                        Value = value,
                        Maybe = i < stack.Count - 1,
                        About = api == "Player" && args.Length > 2 && args[2] is "center" or "mental",
                    }
                );
                return;
            }
        }

        // ---- 選項列：NormalOptionButton / BreakOptionButton.UpdateContent 之後 ----

        // 遊戲每次都從 _source 重寫選項文字，所以附加一次不會越疊越長
        public static void RowUpdated(Component row, string textField)
        {
            if (!_enabled)
                return;
            string source = Traverse.Create(row).Field("_source").GetValue<Text>()?.text;
            List<Effect> effects = source == null ? null : Find(source);
            if (effects == null)
                return;
            string hint = Hint(effects);
            if (hint.Length == 0)
                return;
            foreach (Text text in Traverse.Create(row).Field(textField).GetValue<Text[]>() ?? Array.Empty<Text>())
            {
                if (text == null)
                    continue;
                text.supportRichText = true;
                text.text += $" <size={Mathf.Max(10, Mathf.RoundToInt(text.fontSize * 0.75f))}>（{hint}）</size>";
            }
        }

        private static List<Effect> Find(string source)
        {
            foreach (Dictionary<string, List<Effect>> options in Recent)
            {
                if (options.TryGetValue(source, out List<Effect> effects))
                    return effects;
            }
            return null;
        }

        // 一定發生的逐項列出，旗標排在數值、好感、物品、天賦後面；判定之下的合成一段「可能：…」。
        // 有些選項的判定之下有十幾項，太多就截短，免得蓋掉整個選單
        private static string Hint(List<Effect> effects)
        {
            List<string> sure = Parts(effects.Where(effect => !effect.Maybe));
            List<string> maybe = Parts(effects.Where(effect => effect.Maybe)).Except(sure).ToList();
            if (maybe.Count > 0)
                sure.Add("可能：" + string.Join("、", maybe));
            return string.Join("、", sure);
        }

        private const int MaxParts = 6;

        private static List<string> Parts(IEnumerable<Effect> effects)
        {
            List<string> parts = effects
                .OrderBy(effect => effect.Api is "AddFlag" or "SetFlag")
                .Select(effect => Describe(effect.Api, effect.Key, effect.Value, effect.About))
                .Where(text => text != null)
                .Distinct()
                .ToList();
            return parts.Count > MaxParts ? parts.Take(MaxParts).Append("…").ToList() : parts;
        }

        private static string Describe(string api, string key, int value, bool about)
        {
            switch (api)
            {
                case "Player":
                    return Change(Stat(key), value, about: about);
                case "SetPlayer":
                    return $"{Stat(key)} 設為 {value}";
                case "Character":
                    return Change(Character(key) + " 好感", value);
                case "SetCharacter":
                    return $"{Character(key)} 好感設為 {value}";
                case "AddBook":
                case "RemoveBook":
                    return Change(Item(ItemDatabase.Instance?.Books, key), value, true);
                case "AddMisc":
                case "RemoveMisc":
                    return Change(Item(ItemDatabase.Instance?.Miscs, key), value, true);
                case "AddSpecial":
                case "RemoveSpecial":
                    return Change(Item(ItemDatabase.Instance?.Special, key), value, true);
                case "AddTalent":
                    return Change("天賦 " + Talent(key), value);
                case "AddFlag":
                    return $"{FlagName(key)} {(value >= 0 ? "+" : "")}{value}";
                case "SetFlag":
                    return $"{FlagName(key)} = {value}";
                default:
                    return null;
            }
        }

        private static string Change(string name, int value, bool count = false, bool about = false)
        {
            string amount =
                count
                    ? (
                        value < 0 ? "失去"
                        : value == 1 ? "獲得"
                        : $"獲得 ×{value}"
                    )
                : value >= 0 ? $"+{value}"
                : value.ToString();
            string text = count ? $"{amount} {name}" : $"{name} {(about ? "約" : "")}{amount}";
            return $"<color={(value >= 0 ? Rise : Fall)}>{text}</color>";
        }

        // 和遊戲畫面一樣的名稱：語系裡的 PlayerStat/mental（心相）、Character/brother1（唐布衣）；
        // 沒有的話用列舉的名字（心理衛生、大師兄）
        private static string Stat(string key) => Localized("PlayerStat/" + key) ?? Name<GameStatType>(key);

        private static string Character(string key) => Localized("Character/" + key) ?? Name<RelationshipStatType>(key);

        private static string Localized(string key)
        {
            string text = Plugin.Locale.GetString(key);
            return string.IsNullOrEmpty(text) || text == key ? null : text;
        }

        // 腳本用的是列舉欄位上 StringValue 標的英文鍵（mental），列舉的名字是中文（心理衛生）
        private static readonly Dictionary<Type, Dictionary<string, string>> Names = new();

        private static string Name<T>(string key)
            where T : Enum
        {
            if (!Names.TryGetValue(typeof(T), out Dictionary<string, string> names))
            {
                Names[typeof(T)] = names = new Dictionary<string, string>();
                foreach (FieldInfo field in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    object attribute = field
                        .GetCustomAttributes(false)
                        .FirstOrDefault(found => found.GetType().Name == "StringValueAttribute");
                    if (attribute != null && Traverse.Create(attribute).Property("StringValue").GetValue() is string id)
                        names[id] = field.Name;
                }
            }
            return names.TryGetValue(key, out string name) ? name : key;
        }

        // 和「顯示本段劇情旗標」一樣：名稱加上備註的第一行
        private static string FlagName(string id) =>
            MissionManagerData.Instance?.GetFlag(id) is FlagData flag ? GameText.Flag(flag) : id;

        private static string Item(ItemDataCollection items, string id)
        {
            ItemData item = items?.List.FirstOrDefault(found => found != null && found.Id == id);
            return item == null ? id : Plugin.ItemName(item);
        }

        private static string Talent(string id)
        {
            PlayerTalentData talent = PlayerStatManagerData.Instance?.Talents.List.FirstOrDefault(found =>
                found != null && found.Id == id
            );
            return talent == null ? id : Plugin.TalentName(talent);
        }
    }
}
