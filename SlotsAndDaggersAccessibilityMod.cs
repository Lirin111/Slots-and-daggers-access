using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(SlotsAndDaggersAccessibility.AccessibilityMod), "Slots And Daggers Accessibility", "1.1.0", "Accessibility Team")]
[assembly: MelonGame("Friedemann", "SlotsAndDaggers")]
// MelonLoader would otherwise apply every patch a second time on top of ApplyPatches()
[assembly: HarmonyDontPatchAll]

namespace SlotsAndDaggersAccessibility
{
    public class AccessibilityMod : MelonMod
    {
        // NVDA Controller Client P/Invoke - has proper speech queuing
        [DllImport("nvdaControllerClient64.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvdaController_testIfRunning();

        [DllImport("nvdaControllerClient64.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvdaController_speakText([MarshalAs(UnmanagedType.LPWStr)] string text);

        [DllImport("nvdaControllerClient64.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvdaController_cancelSpeech();

        // TOLK P/Invoke declarations
        [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Tolk_Load();

        [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Tolk_Unload();

        [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern bool Tolk_Speak([MarshalAs(UnmanagedType.LPWStr)] string text, bool interrupt);

        [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern IntPtr Tolk_DetectScreenReader();

        private static bool tolkInitialized = false;
        private static bool useNVDADirect = false;
        private static GameObject lastSelectedObject = null;
        private static string lastAnnouncedText = "";
        private static float lastAnnouncementTime = 0f;
        // Same text arriving twice within this window is treated as a duplicate
        private const float ANNOUNCEMENT_COOLDOWN = 0.25f;

        public static GameState previousGameState = GameState.NoState;
        public static bool suppressNextButtonAnnouncement = false;
        public static float suppressUIFeedbackUntil = 0f;
        // Drop the next PrintMessageToDisplay (used for the stale "press space to spin" message)
        public static bool skipNextPrint = false;

        // While > 0, UIFeedbackManager.PrintMessageToDisplay is spoken as a focus announcement
        // (interrupting, unfiltered). Used for game Select() methods that print the focused item.
        public static int focusPrintDepth = 0;
        // While > 0, UIFeedbackManager.PrintMessageToDisplay is not spoken at all
        // (the mod announces that item itself).
        public static int suppressPrintDepth = 0;

        // Text to put in front of the next focus announcement (e.g. "Bought X. 5 coins left.")
        private static string pendingFocusPrefix = null;
        private static float pendingFocusPrefixTime = 0f;
        private const float FOCUS_PREFIX_TIMEOUT = 0.5f;

        public override void OnInitializeMelon()
        {
            LoggerInstance.Msg("Initializing Slots And Daggers Accessibility Mod...");

            // Try NVDA Controller Client first for proper queuing
            try
            {
                int result = nvdaController_testIfRunning();
                if (result == 0)
                {
                    useNVDADirect = true;
                    LoggerInstance.Msg("NVDA Controller Client initialized successfully");
                    nvdaController_speakText("Slots And Daggers Accessibility Mod loaded successfully");
                }
                else
                {
                    throw new Exception("NVDA not running");
                }
            }
            catch
            {
                // Fallback to TOLK
                try
                {
                    Tolk_Load();
                    tolkInitialized = true;

                    IntPtr srPtr = Tolk_DetectScreenReader();
                    string screenReaderName = srPtr != IntPtr.Zero ? Marshal.PtrToStringUni(srPtr) : "None";

                    LoggerInstance.Msg($"TOLK initialized successfully. Screen reader detected: {screenReaderName}");
                    Speak("Slots And Daggers Accessibility Mod loaded successfully", true);
                }
                catch (Exception ex)
                {
                    LoggerInstance.Error($"Failed to initialize screen reader support: {ex.Message}");
                }
            }

            ApplyPatches();
        }

        // Patch each class separately so that a single broken patch (e.g. after a game update)
        // doesn't prevent all the others from being applied.
        private void ApplyPatches()
        {
            int ok = 0, failed = 0;
            foreach (Type type in typeof(AccessibilityMod).Assembly.GetTypes())
            {
                if (!type.GetCustomAttributes(typeof(HarmonyPatch), false).Any()) continue;
                try
                {
                    HarmonyInstance.CreateClassProcessor(type).Patch();
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    LoggerInstance.Error($"Failed to apply patch {type.Name}: {ex.Message}");
                }
            }
            LoggerInstance.Msg($"Harmony patches applied: {ok} succeeded, {failed} failed");
        }

        public override void OnDeinitializeMelon()
        {
            if (tolkInitialized)
            {
                LoggerInstance.Msg("Unloading TOLK...");
                Tolk_Unload();
                tolkInitialized = false;
            }
        }

        public override void OnUpdate()
        {
            TrackUserInput();
            MouseControl.Update();
            CheckUIFocusChanges();
            FlushStaleFocusPrefix();
            CoinTracker.Tick();
            CoinGainAnnouncer.Tick();
            WheelStopAnnouncer.Poll();
            HandleHotkeys();
        }

        // ============================
        // User input tracking
        // ============================

        // Focus changes shortly after a key/button press come from the player and interrupt
        // speech. Focus changes the game makes on its own (new screen, after combat...) are
        // queued so they don't cut off what was being said.
        private static float lastUserInputTime = -100f;
        private const float USER_INPUT_WINDOW = 0.4f;

        public static bool RecentUserInput => Time.unscaledTime - lastUserInputTime < USER_INPUT_WINDOW;

        private static void TrackUserInput()
        {
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            if (keyboard != null && keyboard.anyKey.wasPressedThisFrame)
            {
                lastUserInputTime = Time.unscaledTime;
                return;
            }
            var gamepad = UnityEngine.InputSystem.Gamepad.current;
            if (gamepad == null) return;
            if (gamepad.dpad.up.wasPressedThisFrame || gamepad.dpad.down.wasPressedThisFrame ||
                gamepad.dpad.left.wasPressedThisFrame || gamepad.dpad.right.wasPressedThisFrame ||
                gamepad.buttonSouth.wasPressedThisFrame || gamepad.buttonEast.wasPressedThisFrame ||
                gamepad.buttonNorth.wasPressedThisFrame || gamepad.buttonWest.wasPressedThisFrame ||
                gamepad.startButton.wasPressedThisFrame || gamepad.selectButton.wasPressedThisFrame ||
                gamepad.leftStick.ReadValue().sqrMagnitude > 0.25f || gamepad.rightStick.ReadValue().sqrMagnitude > 0.25f)
            {
                lastUserInputTime = Time.unscaledTime;
            }
        }

        // ============================
        // Hotkeys
        // ============================

        private void HandleHotkeys()
        {
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            var gamepad = UnityEngine.InputSystem.Gamepad.current;

            // F2 = toggle the mouse (disabled by default, see MouseControl)
            if (keyboard != null && keyboard.f2Key.wasPressedThisFrame)
            {
                MouseControl.Toggle();
            }

            // P / left trigger = player status (coins only in the upgrade shop, chips in the modifier shop)
            bool statusPressed = (keyboard != null && keyboard.pKey.wasPressedThisFrame) ||
                                 (gamepad != null && gamepad.leftTrigger.wasPressedThisFrame);
            // E / right trigger = enemy status
            bool enemyPressed = (keyboard != null && keyboard.eKey.wasPressedThisFrame) ||
                                (gamepad != null && gamepad.rightTrigger.wasPressedThisFrame);

            if (statusPressed)
            {
                if (previousGameState == GameState.UpgradeShop)
                {
                    AnnounceCoins();
                }
                else if (IsInGameplay())
                {
                    AnnouncePlayerStatus();
                }
                else if (Main.ModifierManager != null && Main.ModifierManager.gameObject.activeInHierarchy)
                {
                    AnnounceChips();
                }
            }

            if (enemyPressed && IsInGameplay())
            {
                AnnounceEnemyStatus();
            }
        }

        private static bool IsInGameplay()
        {
            return previousGameState == GameState.Spinning ||
                   previousGameState == GameState.ExecutingSlots ||
                   previousGameState == GameState.UsePowerUps ||
                   previousGameState == GameState.PlayerAttack ||
                   previousGameState == GameState.EncounterAttack ||
                   previousGameState == GameState.UpgradeShop ||
                   previousGameState == GameState.NewEncounter;
        }

        // Values formatted the way the game displays them on screen
        public static int PlayerDisplay(float value) => Mathf.FloorToInt(value);
        public static int EnemyDisplay(float value) => Mathf.CeilToInt(value);

        // Coins are shown as "$" in the game
        public static string Money(int amount) => amount + "$";

        public static string Plural(int count, string singular, string plural = null)
        {
            return count == 1 ? singular : (plural ?? singular + "s");
        }

        private void AnnounceCoins()
        {
            if (Main.PlayerInventory == null)
            {
                SpeakImmediate("Coins unavailable");
                return;
            }
            int coins = CoinTracker.ProjectedTotal;
            SpeakImmediate(Money(coins));
        }

        private void AnnounceChips()
        {
            if (Main.PlayerInventory == null)
            {
                SpeakImmediate("Chips unavailable");
                return;
            }
            int chips = Main.PlayerInventory.Chips;
            SpeakImmediate($"{chips} {Plural(chips, "chip")}");
        }

        private void AnnouncePlayerStatus()
        {
            var hm = Main.HealthManager;
            if (hm == null || Main.PlayerInventory == null)
            {
                SpeakImmediate("Player status unavailable");
                return;
            }

            int coins = CoinTracker.ProjectedTotal;
            string status = $"Health {PlayerDisplay(hm.CurrentHealth)} of {PlayerDisplay(hm.MaxHealth)}. " +
                            $"Shield {PlayerDisplay(hm.CurrentShield)}. " +
                            $"{Money(coins)}.";
            SpeakImmediate(status);
        }

        private void AnnounceEnemyStatus()
        {
            if (Main.EncounterManager == null || Main.EncounterManager.CurrentEncounter == null)
            {
                SpeakImmediate("No enemy");
                return;
            }

            var encounter = Main.EncounterManager.CurrentEncounter;
            var sb = new StringBuilder();
            sb.AppendFormat("{0}. Health {1} of {2}",
                encounter.name.Replace("(Clone)", "").Trim(),
                EnemyDisplay(encounter.CurrentHealth),
                EnemyDisplay(encounter.FullHealth));

            if (encounter.CurrentShield > 0)
            {
                sb.AppendFormat(". Shield {0}", EnemyDisplay(encounter.CurrentShield));
            }

            if (encounter.PoisonSum > 0)
            {
                sb.AppendFormat(". Poisoned {0}", Mathf.CeilToInt(encounter.PoisonSum));
            }

            try
            {
                int stuns = Traverse.Create(encounter).Field("stuns").GetValue<int>();
                if (stuns > 0) sb.Append(". Stunned");
            }
            catch { }

            string intent = DescribeNextAction(encounter);
            if (!string.IsNullOrEmpty(intent))
            {
                sb.Append(". Next: ").Append(intent);
            }

            SpeakImmediate(sb.ToString());
        }

        private static string DescribeNextAction(Encounter encounter)
        {
            Encounter.SpecialAction action;
            try
            {
                action = encounter.GetNextAction();
            }
            catch
            {
                return null;
            }
            if (action == null) return null;

            switch (action.type)
            {
                case Encounter.SpecialAction.Type.Attack:
                    var parts = new List<string>();
                    // The game floors attack strength before hitting
                    int phys = Mathf.FloorToInt(action.physicalStrength);
                    int mag = Mathf.FloorToInt(action.magicalStrength);
                    if (phys > 0 && action.physicalAttacks > 0)
                        parts.Add(action.physicalAttacks > 1 ? $"{action.physicalAttacks} physical attacks of {phys}" : $"physical attack {phys}");
                    if (mag > 0 && action.magicalAttacks > 0)
                        parts.Add(action.magicalAttacks > 1 ? $"{action.magicalAttacks} magical attacks of {mag}" : $"magical attack {mag}");
                    return parts.Count > 0 ? string.Join(", ", parts.ToArray()) : null;
                case Encounter.SpecialAction.Type.Shield:
                    return "raise shield";
                case Encounter.SpecialAction.Type.Heal:
                    return "heal";
                case Encounter.SpecialAction.Type.SpawnCoins:
                    return "drop coins";
                case Encounter.SpecialAction.Type.StealCoins:
                    return $"steal {Money(action.stealCoinsAmount)}";
                case Encounter.SpecialAction.Type.CurseWheels:
                    return "curse wheels";
                case Encounter.SpecialAction.Type.CurseSymbol:
                    return "curse a symbol";
                default:
                    return action.type.ToString();
            }
        }

        // ============================
        // UI focus
        // ============================

        private void CheckUIFocusChanges()
        {
            if (EventSystem.current == null) return;

            GameObject currentSelected = EventSystem.current.currentSelectedGameObject;

            if (currentSelected != lastSelectedObject && currentSelected != null)
            {
                lastSelectedObject = currentSelected;

                // Don't announce UI during splash screen/loading or when no proper game state
                if (previousGameState == GameState.SplashScreen ||
                    previousGameState == GameState.NoState ||
                    Main.GameManager == null ||
                    Main.GameManager.CurrentGameState == GameState.SplashScreen ||
                    Main.GameManager.CurrentGameState == GameState.NoState)
                {
                    return;
                }

                if (suppressNextButtonAnnouncement)
                {
                    suppressNextButtonAnnouncement = false;
                    return;
                }

                AnnounceUIElement(currentSelected);
            }
        }

        public static void SetFocusPrefix(string prefix)
        {
            pendingFocusPrefix = prefix;
            pendingFocusPrefixTime = Time.unscaledTime;
        }

        private static string TakeFocusPrefix()
        {
            string prefix = pendingFocusPrefix;
            pendingFocusPrefix = null;
            return string.IsNullOrEmpty(prefix) ? "" : prefix + " ";
        }

        // If focus didn't move after e.g. a purchase, still speak the pending message
        private static void FlushStaleFocusPrefix()
        {
            if (pendingFocusPrefix != null && Time.unscaledTime - pendingFocusPrefixTime > FOCUS_PREFIX_TIMEOUT)
            {
                SpeakImmediate(TakeFocusPrefix());
            }
        }

        // Announcement for the newly focused item. Interrupts only if the player just pressed
        // something; focus moved by the game itself is queued behind what's being said.
        public static void SpeakFocus(string text)
        {
            text = TakeFocusPrefix() + text;
            if (RecentUserInput)
                SpeakImmediate(text);
            else
                Speak(text, false);
        }

        public static string SymbolName(SlotSymbol symbol)
        {
            if (symbol == null) return "";
            string name = null;
            try { name = symbol.displayNameLocalized?.GetLocalizedString(); } catch { }
            return string.IsNullOrEmpty(name) ? symbol.DisplayName : name;
        }

        private void AnnounceUIElement(GameObject obj)
        {
            if (obj == null) return;

            // Modifier shop. Description() already contains the chip cost.
            var modDongle = obj.GetComponent<ModDongle>();
            if (modDongle != null && modDongle.Modifier != null)
            {
                var modifier = modDongle.Modifier;
                string level = modifier.CurrentLevel >= modifier.maxLevel
                    ? "Maxed out"
                    : $"Level {modifier.CurrentLevel} of {modifier.maxLevel}";
                SpeakFocus(modifier.Description() + ". " + level);
                return;
            }

            var upgradeShopOption = obj.GetComponent<UpgradeShopOption>();
            if (upgradeShopOption != null)
            {
                SpeakFocus(DescribeUpgradeShopOption(upgradeShopOption));
                return;
            }

            // Symbol inventory (upgrade shop / symbol removal). The game only prints the
            // description, so add the name.
            var inventoryIcon = obj.GetComponent<SlotSymbolInventoryIcon>();
            if (inventoryIcon != null && inventoryIcon.SlotSymbol != null)
            {
                var symbol = inventoryIcon.SlotSymbol;
                string text = $"{SymbolName(symbol)}, level {symbol.CurrentLevel}. {symbol.GetDescription()}";
                if (Main.UpgradeShopManager != null && Main.UpgradeShopManager.SlotRemovalModeActive)
                {
                    text = "Remove " + text;
                }
                SpeakFocus(text);
                return;
            }

            var progressIcon = obj.GetComponent<ProgressIcon>();
            if (progressIcon != null)
            {
                var t = Traverse.Create(progressIcon);
                string displayName = t.Field("displayName").GetValue<string>();
                if (displayName != null)
                {
                    string description = t.Field("description").GetValue<string>();
                    bool unlocked = t.Field("unlocked").GetValue<bool>();

                    string announcement = displayName;
                    if (!unlocked)
                        announcement += ". Locked";
                    else if (!string.IsNullOrEmpty(description))
                        announcement += ". " + description;

                    SpeakFocus(announcement);
                    return;
                }
            }

            // These announce themselves through their game Select() methods (see patches below)
            if (obj.GetComponent<LevelSelectButton>() != null ||
                obj.GetComponent<EquipmentSelectionButton>() != null ||
                obj.GetComponent<PowerUpButton>() != null)
            {
                return;
            }

            var slider = obj.GetComponent<Slider>();
            if (slider != null)
            {
                string sliderName = GetUIElementLabel(obj);
                if (string.IsNullOrEmpty(sliderName))
                {
                    sliderName = obj.name.Replace("Slider", "").Replace("slider", "");
                }
                SpeakFocus(string.Format("{0}: {1}%", sliderName, SliderPercent(slider)));
                return;
            }

            var toggle = obj.GetComponent<Toggle>();
            if (toggle != null)
            {
                string toggleName = GetUIElementLabel(obj);
                if (string.IsNullOrEmpty(toggleName))
                {
                    toggleName = obj.name.Replace("Toggle", "").Replace("toggle", "");
                }
                SpeakFocus(string.Format("{0}: {1}", toggleName, toggle.isOn ? "On" : "Off"));
                return;
            }

            var dropdown = obj.GetComponent<TMPro.TMP_Dropdown>();
            if (dropdown != null)
            {
                string dropdownName = GetUIElementLabel(obj);
                if (string.IsNullOrEmpty(dropdownName))
                {
                    dropdownName = obj.name.Replace("Dropdown", "").Replace("dropdown", "");
                }
                string selectedOption = dropdown.value >= 0 && dropdown.value < dropdown.options.Count
                    ? dropdown.options[dropdown.value].text
                    : "";
                SpeakFocus(string.Format("{0}: {1}", dropdownName, selectedOption));
                return;
            }

            Button button = obj.GetComponent<Button>();
            if (button != null)
            {
                string buttonText = GetButtonText(obj);

                // Don't announce the STOP button (start/stop spinning button)
                if (string.IsNullOrEmpty(buttonText) || buttonText.ToUpper().Contains("STOP"))
                {
                    return;
                }

                string announcement = buttonText;
                var hm = Main.HealthManager;
                if (hm != null)
                {
                    string lowerText = buttonText.ToLower();
                    string lowerName = obj.name.ToLower();
                    if (lowerText.Contains("health") || lowerText.Contains("hp") || lowerName.Contains("health"))
                    {
                        announcement = $"{buttonText}: {PlayerDisplay(hm.CurrentHealth)} of {PlayerDisplay(hm.MaxHealth)}";
                    }
                    else if (lowerText.Contains("shield") || lowerName.Contains("shield"))
                    {
                        announcement = $"{buttonText}: {PlayerDisplay(hm.CurrentShield)}";
                    }
                }

                if (!button.interactable)
                {
                    announcement += ", unavailable";
                }

                SpeakFocus(announcement);
            }
        }

        public static string DescribeUpgradeShopOption(UpgradeShopOption option)
        {
            var t = Traverse.Create(option);
            string name = t.Field("displayName").GetValue<string>() ?? option.name;
            string description = t.Field("description").GetValue<string>();
            int cost = t.Field("upgradeCost").GetValue<int>();
            bool isLevelUp = t.Field("isLevelUpOption").GetValue<bool>();
            string type = t.Field("type").GetValue()?.ToString();

            var sb = new StringBuilder(name);
            if (isLevelUp) sb.Append(", level up");

            if (option.HasBeenBought)
            {
                sb.Append(". Bought");
                return sb.ToString();
            }
            if (!option.interactivityEnabled)
            {
                sb.Append(". Unavailable");
            }

            int coins = Main.PlayerInventory != null ? Main.PlayerInventory.TotalCoins : 0;
            // Reroll and removal descriptions already contain their price
            if (type != "RemoveSymbol" && type != "RemovePowerUp" && type != "Reroll")
            {
                sb.AppendFormat(". Costs {0}", Money(cost));
            }
            if (coins < cost) sb.Append(", can't afford");

            if (!string.IsNullOrEmpty(description))
            {
                sb.Append(". ").Append(description);
            }
            return sb.ToString();
        }

        public static int SliderPercent(Slider slider)
        {
            float range = slider.maxValue - slider.minValue;
            if (range <= 0f) return 0;
            return Mathf.RoundToInt((slider.value - slider.minValue) / range * 100f);
        }

        private string GetUIElementLabel(GameObject obj)
        {
            // Try to find a label in parent or sibling objects
            Transform parent = obj.transform.parent;
            if (parent != null)
            {
                foreach (Transform child in parent)
                {
                    var tmp = child.GetComponent<TMPro.TextMeshProUGUI>();
                    if (tmp != null && !string.IsNullOrEmpty(tmp.text) && child.gameObject != obj)
                    {
                        return tmp.text;
                    }
                }
            }

            var tmpSelf = obj.GetComponentInChildren<TMPro.TextMeshProUGUI>();
            if (tmpSelf != null && !string.IsNullOrEmpty(tmpSelf.text))
            {
                return tmpSelf.text;
            }

            return null;
        }

        private string GetButtonText(GameObject obj)
        {
            var tmp = obj.GetComponentInChildren<TMPro.TextMeshProUGUI>();
            if (tmp != null && !string.IsNullOrEmpty(tmp.text))
            {
                return CleanButtonText(tmp.text);
            }

            var text = obj.GetComponentInChildren<UnityEngine.UI.Text>();
            if (text != null && !string.IsNullOrEmpty(text.text))
            {
                return CleanButtonText(text.text);
            }

            return CleanButtonText(obj.name);
        }

        private string CleanButtonText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            text = text.Replace("Button Icon ", "");
            text = text.Replace("Button ", "");
            text = text.Replace("button icon ", "");
            text = text.Replace("button ", "");
            text = text.Replace("(Clone)", "");

            return text.Trim();
        }

        // ============================
        // Speech
        // ============================

        // Speak immediately, interrupting current speech (for UI elements)
        public static void SpeakImmediate(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            try
            {
                string cleanText = CleanText(text);
                if (string.IsNullOrEmpty(cleanText)) return;

                MelonLogger.Msg($"[SPEAK!] State: {previousGameState} | Text: {cleanText}");
                if (useNVDADirect)
                {
                    nvdaController_cancelSpeech();
                    nvdaController_speakText(cleanText);
                }
                else if (tolkInitialized)
                {
                    Tolk_Speak(cleanText, true);
                }
                lastAnnouncedText = text;
                lastAnnouncementTime = Time.unscaledTime;
            }
            catch (Exception ex)
            {
                MelonLogger.Error("Failed to speak immediate: " + ex.Message);
            }
        }

        // Queued speech (interrupt optional)
        public static void Speak(string text, bool interrupt = false)
        {
            if (string.IsNullOrEmpty(text)) return;

            // Prevent duplicate announcements within cooldown period
            if (text == lastAnnouncedText && Time.unscaledTime - lastAnnouncementTime < ANNOUNCEMENT_COOLDOWN)
            {
                return;
            }

            try
            {
                string cleanText = CleanText(text);
                if (string.IsNullOrEmpty(cleanText)) return;

                MelonLogger.Msg($"[SPEAK] State: {previousGameState} | Interrupt: {interrupt} | Text: {cleanText}");

                if (useNVDADirect)
                {
                    if (interrupt)
                    {
                        nvdaController_cancelSpeech();
                    }
                    nvdaController_speakText(cleanText);
                }
                else if (tolkInitialized)
                {
                    Tolk_Speak(cleanText, interrupt);
                }
                lastAnnouncedText = text;
                lastAnnouncementTime = Time.unscaledTime;
            }
            catch (Exception ex)
            {
                MelonLogger.Error("Failed to speak: " + ex.Message);
            }
        }

        // Strips rich text tags and turns line breaks into sentence breaks
        private static string CleanText(string text)
        {
            var sb = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '<')
                {
                    int end = text.IndexOf('>', i + 1);
                    if (end > i)
                    {
                        i = end + 1;
                        continue;
                    }
                }
                sb.Append(c);
                i++;
            }

            var lines = sb.ToString()
                          .Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                          .Select(l => l.Trim())
                          .Where(l => l.Length > 0)
                          .ToList();
            var result = new StringBuilder();
            for (int n = 0; n < lines.Count; n++)
            {
                result.Append(lines[n]);
                if (n < lines.Count - 1)
                {
                    char last = lines[n][lines[n].Length - 1];
                    result.Append(char.IsPunctuation(last) ? " " : ". ");
                }
            }
            return result.ToString().Trim();
        }
    }

    // ============================
    // Coin tracking
    // ============================

    // Coins are spawned as physics objects and only enter the inventory a bit later, so
    // PlayerInventory.TotalCoins lags behind. Track coins that are on their way.
    public static class CoinTracker
    {
        private static int pending = 0;
        private static float lastSpawnTime = 0f;
        private const float PENDING_TIMEOUT = 5f;

        public static void AddPending(int amount)
        {
            if (amount <= 0) return;
            pending += amount;
            lastSpawnTime = Time.unscaledTime;
        }

        public static void CoinArrived()
        {
            if (pending > 0) pending--;
        }

        // Coins that hit the max-coin cap never arrive; forget about them after a while
        public static void Tick()
        {
            if (pending > 0 && Time.unscaledTime - lastSpawnTime > PENDING_TIMEOUT)
            {
                pending = 0;
            }
        }

        public static int ProjectedTotal
        {
            get
            {
                var inv = Main.PlayerInventory;
                if (inv == null) return 0;
                int total = inv.TotalCoins + pending;
                return inv.MaxCoins > 0 ? Mathf.Min(total, inv.MaxCoins) : total;
            }
        }
    }

    [HarmonyPatch(typeof(UIFeedbackManager), "SpawnCoinsInternal")]
    public class UIFeedbackManager_SpawnCoinsInternal_Patch
    {
        static void Prefix(int amount)
        {
            CoinTracker.AddPending(amount);
            if (SpinResults.Collecting)
                SpinResults.AddCoins(amount);
            else
                CoinGainAnnouncer.Add(amount);
        }
    }

    [HarmonyPatch(typeof(UIFeedbackManager), "SpawnCoinsFromAbove")]
    public class UIFeedbackManager_SpawnCoinsFromAbove_Patch
    {
        static void Prefix(int amount)
        {
            if (Main.GameManager != null &&
                Main.GameManager.CurrentGameState != GameState.GameOver &&
                Main.GameManager.CurrentGameState != GameState.NoGameSession)
            {
                CoinTracker.AddPending(amount);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerInventory), "AddCoin")]
    public class PlayerInventory_AddCoin_Patch
    {
        static void Postfix()
        {
            CoinTracker.CoinArrived();
        }
    }

    // Coins gained outside slot execution (enemy defeat reward, quick kill bonus, power-ups,
    // refunds...). Gains arriving close together are combined into one announcement.
    public static class CoinGainAnnouncer
    {
        private static int amount = 0;
        private static float lastAddTime = 0f;
        private const float QUIET_TIME = 0.8f;

        public static void Add(int coins)
        {
            var state = AccessibilityMod.previousGameState;
            if (coins <= 0 || state == GameState.NoState || state == GameState.SplashScreen ||
                state == GameState.EquipmentSelect || state == GameState.StartNewGame ||
                state == GameState.GameOver || state == GameState.NoGameSession)
            {
                return;
            }
            amount += coins;
            lastAddTime = Time.unscaledTime;
        }

        public static void Tick()
        {
            if (amount > 0 && Time.unscaledTime - lastAddTime > QUIET_TIME)
            {
                AccessibilityMod.Speak($"Gained {AccessibilityMod.Money(amount)}. Total {AccessibilityMod.Money(CoinTracker.ProjectedTotal)}", false);
                amount = 0;
            }
        }
    }

    // Announces the symbol of each wheel as it stops, using the game's final pick (which can
    // differ from what Stop() returned when a lucky roll overwrites the outcome).
    public static class WheelStopAnnouncer
    {
        public static bool lucky, critical, megaCritical;
        private static int announced = 0;

        public static void Reset()
        {
            announced = 0;
            lucky = critical = megaCritical = false;
        }

        public static void Poll()
        {
            var swm = Main.SpinnerWheelManager;
            if (swm == null || AccessibilityMod.previousGameState != GameState.Spinning) return;

            var picked = Traverse.Create(swm).Field("pickedSymbols").GetValue<List<SlotSymbol>>();
            if (picked == null) return;
            if (picked.Count < announced) announced = 0;
            if (picked.Count == announced) return;

            var sb = new StringBuilder();
            if (lucky && announced > 0) sb.Append("Lucky! ");
            var names = new List<string>();
            for (int i = announced; i < picked.Count; i++)
            {
                names.Add(AccessibilityMod.SymbolName(picked[i]));
            }
            sb.Append(string.Join(", ", names.ToArray()));
            // The lucky roll happens on the first wheel, before the other wheels are forced
            if (lucky && announced == 0) sb.Append(". Lucky!");
            if (megaCritical) sb.Append(". Mega critical!");
            else if (critical) sb.Append(". Critical!");

            announced = picked.Count;
            lucky = critical = megaCritical = false;
            AccessibilityMod.Speak(sb.ToString(), false);
        }
    }

    // A blind player doesn't use the mouse, but the game reacts to the (invisible) pointer:
    // hovering selects buttons, so items moving or growing under a resting pointer steal focus.
    // The mouse is disabled while the game runs; F2 toggles it back.
    public static class MouseControl
    {
        private static bool mouseEnabled = false;
        private static float nextCheck = 0f;

        // Re-checked every second in case the device is re-added
        public static void Update()
        {
            if (mouseEnabled || Time.unscaledTime < nextCheck) return;
            nextCheck = Time.unscaledTime + 1f;
            foreach (var device in UnityEngine.InputSystem.InputSystem.devices)
            {
                if (device is UnityEngine.InputSystem.Mouse && device.enabled)
                {
                    UnityEngine.InputSystem.InputSystem.DisableDevice(device);
                    MelonLogger.Msg("Mouse disabled (F2 to toggle)");
                }
            }
        }

        public static void Toggle()
        {
            mouseEnabled = !mouseEnabled;
            foreach (var device in UnityEngine.InputSystem.InputSystem.devices)
            {
                if (!(device is UnityEngine.InputSystem.Mouse)) continue;
                if (mouseEnabled) UnityEngine.InputSystem.InputSystem.EnableDevice(device);
                else UnityEngine.InputSystem.InputSystem.DisableDevice(device);
            }
            AccessibilityMod.SpeakImmediate(mouseEnabled ? "Mouse enabled" : "Mouse disabled");
        }
    }

    // ============================
    // Spin results
    // ============================

    // Collects what actually happened while the slots executed, measured from the game state
    // (health/shield/coin changes), instead of re-computing the game's damage formulas.
    // Announced once when the ExecutingSlots phase ends.
    public static class SpinResults
    {
        public static bool Collecting => AccessibilityMod.previousGameState == GameState.ExecutingSlots;

        private static int attackSymbols, coinSymbols, healSymbols, shieldSymbols, respinSymbols;
        private static bool attackCrit, coinCrit, healCrit, shieldCrit;

        private static float damageDealt;
        private static int hits;
        private static int coinsGained;
        private static float healed;
        private static bool maxHealthIncreased;
        private static bool healedAtFullHealth;
        private static float shieldGained;

        public static void CountAttackSymbol(int symbolCount) { attackSymbols++; attackCrit |= symbolCount >= 3; }
        public static void CountCoinSymbol(int symbolCount) { coinSymbols++; coinCrit |= symbolCount >= 3; }
        public static void CountHealSymbol(int symbolCount)
        {
            healSymbols++;
            healCrit |= symbolCount >= 3;
            var hm = Main.HealthManager;
            if (hm != null && hm.CurrentHealth >= hm.MaxHealth) healedAtFullHealth = true;
        }
        public static void CountShieldSymbol(int symbolCount) { shieldSymbols++; shieldCrit |= symbolCount >= 3; }
        public static void CountRespinSymbol() { respinSymbols++; }

        public static void AddDamage(float amount) { damageDealt += amount; hits++; }
        public static void AddCoins(int amount) { if (Collecting) coinsGained += amount; }
        public static void AddHealing(float amount) { healed += amount; }
        public static void MaxHealthIncreased() { maxHealthIncreased = true; }
        public static void AddShield(float amount) { shieldGained += amount; }

        public static void AnnounceAndReset()
        {
            var hm = Main.HealthManager;
            var encounter = Main.EncounterManager != null ? Main.EncounterManager.CurrentEncounter : null;

            if (attackSymbols > 0 || hits > 0)
            {
                var sb = new StringBuilder();
                if (attackSymbols > 0) sb.AppendFormat("{0} {1}. ", attackSymbols, AccessibilityMod.Plural(attackSymbols, "attack"));
                if (attackCrit) sb.Append("Critical! ");
                sb.AppendFormat("{0} damage. ", Mathf.RoundToInt(damageDealt));
                if (encounter != null)
                {
                    if (encounter.Defeated || encounter.CurrentHealth <= 0f)
                    {
                        sb.Append("Enemy defeated.");
                    }
                    else
                    {
                        sb.AppendFormat("Enemy health {0}", AccessibilityMod.EnemyDisplay(encounter.CurrentHealth));
                        if (encounter.CurrentShield > 0f)
                            sb.AppendFormat(", shield {0}", AccessibilityMod.EnemyDisplay(encounter.CurrentShield));
                    }
                }
                AccessibilityMod.Speak(sb.ToString(), false);
            }

            if (coinSymbols > 0 || coinsGained > 0)
            {
                var sb = new StringBuilder();
                if (coinSymbols > 0) sb.AppendFormat("{0} coin {1}. ", coinSymbols, AccessibilityMod.Plural(coinSymbols, "symbol"));
                if (coinCrit) sb.Append("Critical! ");
                sb.AppendFormat("Gained {0}. ", AccessibilityMod.Money(coinsGained));
                sb.AppendFormat("Total {0}", AccessibilityMod.Money(CoinTracker.ProjectedTotal));
                var inv = Main.PlayerInventory;
                if (inv != null && inv.MaxCoins > 0 && CoinTracker.ProjectedTotal >= inv.MaxCoins)
                    sb.Append(", coin limit reached");
                AccessibilityMod.Speak(sb.ToString(), false);
            }

            if (healSymbols > 0 || healed >= 1f)
            {
                var sb = new StringBuilder();
                if (healSymbols > 0) sb.AppendFormat("{0} heal {1}. ", healSymbols, AccessibilityMod.Plural(healSymbols, "symbol"));
                if (healCrit) sb.Append("Critical! ");
                if (maxHealthIncreased) sb.Append("Max health increased. ");
                int healedRounded = Mathf.RoundToInt(healed);
                if (healedRounded > 0)
                    sb.AppendFormat("Healed {0}. ", healedRounded);
                else if (healedAtFullHealth)
                    sb.Append("Already at full health. ");
                if (hm != null)
                    sb.AppendFormat("Health {0} of {1}", AccessibilityMod.PlayerDisplay(hm.CurrentHealth), AccessibilityMod.PlayerDisplay(hm.MaxHealth));
                AccessibilityMod.Speak(sb.ToString(), false);
            }

            if (shieldSymbols > 0 || shieldGained >= 1f)
            {
                var sb = new StringBuilder();
                if (shieldSymbols > 0) sb.AppendFormat("{0} shield {1}. ", shieldSymbols, AccessibilityMod.Plural(shieldSymbols, "symbol"));
                if (shieldCrit) sb.Append("Critical! ");
                sb.AppendFormat("Gained {0} shield. ", Mathf.RoundToInt(shieldGained));
                if (hm != null)
                {
                    sb.AppendFormat("Shield {0}", AccessibilityMod.PlayerDisplay(hm.CurrentShield));
                    if (!Main.BalancingConfig.ignoreMaxShield && hm.CurrentShield >= hm.MaxShield)
                        sb.Append(", full");
                }
                AccessibilityMod.Speak(sb.ToString(), false);
            }

            if (respinSymbols > 0)
            {
                AccessibilityMod.Speak($"{respinSymbols} respin {AccessibilityMod.Plural(respinSymbols, "symbol")}. Spinning again.", false);
            }

            Reset();
        }

        public static void Reset()
        {
            attackSymbols = coinSymbols = healSymbols = shieldSymbols = respinSymbols = 0;
            attackCrit = coinCrit = healCrit = shieldCrit = false;
            damageDealt = 0f;
            hits = 0;
            coinsGained = 0;
            healed = 0f;
            maxHealthIncreased = false;
            healedAtFullHealth = false;
            shieldGained = 0f;
        }
    }

    // ============================
    // Harmony Patches
    // ============================

    // Track game state. This is a prefix so the state is already up to date while the game runs
    // its state-enter callbacks (which can heal, deal damage or switch state again).
    [HarmonyPatch(typeof(GameManager), "SwitchState")]
    public class GameManager_SwitchState_Patch
    {
        static void Prefix(GameState newState)
        {
            if (AccessibilityMod.previousGameState == GameState.ExecutingSlots && newState != GameState.ExecutingSlots)
            {
                SpinResults.AnnounceAndReset();
                // Skip the game's own per-symbol messages that follow; we just summarized them
                AccessibilityMod.suppressUIFeedbackUntil = Time.time + 1f;
            }
            else if (newState == GameState.ExecutingSlots && AccessibilityMod.previousGameState != GameState.ExecutingSlots)
            {
                SpinResults.Reset();
            }

            AccessibilityMod.previousGameState = newState;

            // Most state announcements come from UIFeedbackManager, which uses localized text
            if (newState == GameState.SplashScreen)
            {
                AccessibilityMod.Speak("Loading...", true);
            }
        }
    }

    // Symbol execution counters. ExecuteCoroutine is an iterator, so these postfixes run when the
    // coroutine is created (before it executes) - only use them for counting, not for values.
    [HarmonyPatch(typeof(SlotSymbolAttack), "ExecuteCoroutine", new Type[] { typeof(int), typeof(Vector3), typeof(SpinnerWheel), typeof(int) })]
    public class SlotSymbolAttack_Execute_Patch
    {
        static void Postfix(SlotSymbol __instance, int symbolCount)
        {
            if (!__instance.IsNested) SpinResults.CountAttackSymbol(symbolCount);
        }
    }

    [HarmonyPatch(typeof(SlotSymbolCoin), "ExecuteCoroutine", new Type[] { typeof(int), typeof(Vector3), typeof(SpinnerWheel), typeof(int) })]
    public class SlotSymbolCoin_Execute_Patch
    {
        static void Postfix(SlotSymbol __instance, int symbolCount)
        {
            if (!__instance.IsNested) SpinResults.CountCoinSymbol(symbolCount);
        }
    }

    [HarmonyPatch(typeof(SlotSymbolHeal), "ExecuteCoroutine", new Type[] { typeof(int), typeof(Vector3), typeof(SpinnerWheel), typeof(int) })]
    public class SlotSymbolHeal_Execute_Patch
    {
        static void Postfix(SlotSymbol __instance, int symbolCount)
        {
            if (!__instance.IsNested) SpinResults.CountHealSymbol(symbolCount);
        }
    }

    [HarmonyPatch(typeof(SlotSymbolShield), "ExecuteCoroutine", new Type[] { typeof(int), typeof(Vector3), typeof(SpinnerWheel), typeof(int) })]
    public class SlotSymbolShield_Execute_Patch
    {
        static void Postfix(SlotSymbol __instance, int symbolCount)
        {
            if (!__instance.IsNested) SpinResults.CountShieldSymbol(symbolCount);
        }
    }

    [HarmonyPatch(typeof(SlotSymbolRespin), "ExecuteCoroutine", new Type[] { typeof(int), typeof(Vector3), typeof(SpinnerWheel), typeof(int) })]
    public class SlotSymbolRespin_Execute_Patch
    {
        static void Postfix(SlotSymbol __instance)
        {
            if (!__instance.IsNested) SpinResults.CountRespinSymbol();
        }
    }

    // Damage dealt to the enemy, measured from its health + shield before and after the hit
    [HarmonyPatch(typeof(Encounter), "Hit", new Type[] { typeof(float), typeof(float), typeof(bool), typeof(int), typeof(bool) })]
    public class Encounter_Hit_Patch
    {
        static void Prefix(Encounter __instance, out float __state)
        {
            __state = __instance.CurrentHealth + __instance.CurrentShield;
        }

        static void Postfix(Encounter __instance, float __state)
        {
            float damage = Mathf.Max(0f, __state - (__instance.CurrentHealth + __instance.CurrentShield));

            if (SpinResults.Collecting)
            {
                SpinResults.AddDamage(damage);
                return;
            }

            // Hits outside slot execution (attack phase, power-ups)
            string announcement = $"{Mathf.RoundToInt(damage)} damage. ";
            if (__instance.Defeated || __instance.CurrentHealth <= 0f)
                announcement += "Enemy defeated.";
            else
                announcement += $"Enemy health {AccessibilityMod.EnemyDisplay(__instance.CurrentHealth)}";
            AccessibilityMod.Speak(announcement, false);
        }
    }

    // Healing, measured (AddHealth is clamped to max health by the game)
    [HarmonyPatch(typeof(HealthManager), "AddHealth")]
    public class HealthManager_AddHealth_Patch
    {
        static void Prefix(HealthManager __instance, out float __state) => __state = __instance.CurrentHealth;

        static void Postfix(HealthManager __instance, float __state) => HealthChange.Report(__instance, __instance.CurrentHealth - __state);
    }

    [HarmonyPatch(typeof(HealthManager), "HealFully")]
    public class HealthManager_HealFully_Patch
    {
        static void Prefix(HealthManager __instance, out float __state) => __state = __instance.CurrentHealth;

        static void Postfix(HealthManager __instance, float __state) => HealthChange.Report(__instance, __instance.CurrentHealth - __state);
    }

    public static class HealthChange
    {
        public static void Report(HealthManager hm, float gained)
        {
            if (gained <= 0f) return;

            if (SpinResults.Collecting)
            {
                SpinResults.AddHealing(gained);
                return;
            }

            // Healing during loading, new runs and after a won fight (full heal) isn't news
            var state = AccessibilityMod.previousGameState;
            if (state != GameState.Spinning && state != GameState.UsePowerUps &&
                state != GameState.PlayerAttack && state != GameState.EncounterAttack)
            {
                return;
            }

            int rounded = Mathf.RoundToInt(gained);
            if (rounded <= 0) return;
            AccessibilityMod.Speak($"Healed {rounded}. Health {AccessibilityMod.PlayerDisplay(hm.CurrentHealth)} of {AccessibilityMod.PlayerDisplay(hm.MaxHealth)}", false);
        }
    }

    [HarmonyPatch(typeof(HealthManager), "IncreaseMaxHealth")]
    public class HealthManager_IncreaseMaxHealth_Patch
    {
        static void Postfix(HealthManager __instance, float amount)
        {
            if (amount <= 0f) return;
            if (SpinResults.Collecting)
            {
                SpinResults.MaxHealthIncreased();
                return;
            }
            if (AccessibilityMod.previousGameState == GameState.UsePowerUps ||
                AccessibilityMod.previousGameState == GameState.UpgradeShop)
            {
                AccessibilityMod.Speak($"Max health increased to {AccessibilityMod.PlayerDisplay(__instance.MaxHealth)}", false);
            }
        }
    }

    // Shield gains, measured (the game caps shield at the current max shield)
    [HarmonyPatch(typeof(HealthManager), "AddShields")]
    public class HealthManager_AddShields_Patch
    {
        static void Prefix(HealthManager __instance, out float __state) => __state = __instance.CurrentShield;

        static void Postfix(HealthManager __instance, float amount, float __state)
        {
            float gained = Mathf.Max(0f, __instance.CurrentShield - __state);

            if (SpinResults.Collecting)
            {
                SpinResults.AddShield(gained);
                return;
            }

            if (amount <= 0f) return;
            int rounded = Mathf.RoundToInt(gained);
            string announcement = rounded > 0
                ? $"Gained {rounded} shield. Shield {AccessibilityMod.PlayerDisplay(__instance.CurrentShield)}"
                : $"Shield already full at {AccessibilityMod.PlayerDisplay(__instance.CurrentShield)}";
            AccessibilityMod.Speak(announcement, false);
        }
    }

    // Damage taken. The game calls this once for the physical and once for the magical part of
    // an enemy attack; shields only absorb physical damage.
    [HarmonyPatch(typeof(HealthManager), "AttackPlayer", new Type[] { typeof(float), typeof(float) })]
    public class HealthManager_AttackPlayer_Patch
    {
        public struct Snapshot
        {
            public float health;
            public float shield;
        }

        static void Prefix(HealthManager __instance, out Snapshot __state)
        {
            __state = new Snapshot { health = __instance.CurrentHealth, shield = __instance.CurrentShield };
        }

        static void Postfix(HealthManager __instance, float physicalStrength, float magicalStrength, Snapshot __state)
        {
            if (physicalStrength <= 0f && magicalStrength <= 0f) return;

            float healthLost = Mathf.Max(0f, __state.health - __instance.CurrentHealth);
            float shieldLost = Mathf.Max(0f, __state.shield - __instance.CurrentShield);
            int total = Mathf.RoundToInt(healthLost + shieldLost);
            int absorbed = Mathf.RoundToInt(shieldLost);

            string kind = physicalStrength > 0f ? "Physical hit" : "Magical hit";
            var sb = new StringBuilder();
            sb.AppendFormat("{0}, {1} damage", kind, total);
            if (absorbed > 0)
            {
                if (absorbed >= total) sb.Append(", all blocked by shield");
                else sb.AppendFormat(", {0} blocked by shield", absorbed);
            }
            sb.AppendFormat(". Health {0}", AccessibilityMod.PlayerDisplay(__instance.CurrentHealth));
            if (__state.shield > 0f)
            {
                sb.AppendFormat(", shield {0}", AccessibilityMod.PlayerDisplay(__instance.CurrentShield));
            }
            AccessibilityMod.Speak(sb.ToString(), false);
        }
    }

    // Speak UI messages
    [HarmonyPatch(typeof(UIFeedbackManager), "PrintMessageToDisplay")]
    public class UIFeedbackManager_PrintMessage_Patch
    {
        static void Postfix(string message)
        {
            if (string.IsNullOrEmpty(message)) return;

            if (AccessibilityMod.suppressPrintDepth > 0)
            {
                return;
            }

            // Description of a focused item (level, equipment, inventory symbol...)
            if (AccessibilityMod.focusPrintDepth > 0)
            {
                AccessibilityMod.SpeakFocus(message);
                return;
            }

            MelonLogger.Msg($"[UIFeedback-Display] State: {AccessibilityMod.previousGameState} | Message: {message}");

            if (AccessibilityMod.skipNextPrint)
            {
                AccessibilityMod.skipNextPrint = false;
                return;
            }

            // Loading and game over: the game prints leftover descriptions here (e.g. a power-up
            // under the mouse). The game over summary is announced by its own patch.
            var state = AccessibilityMod.previousGameState;
            if (state == GameState.NoState || state == GameState.SplashScreen ||
                state == GameState.GameOver || state == GameState.NoGameSession)
            {
                return;
            }

            // Filter out spammy status messages. "STOP" is matched only as a short message so
            // descriptions that merely contain the word aren't dropped.
            string messageLower = message.Trim().ToLower();
            if (messageLower.Contains("executing!") ||
                messageLower.Contains("enemy attacking") ||
                (messageLower.Length <= 10 && messageLower.Contains("stop")))
            {
                return;
            }

            // Suppress the game's per-symbol messages right after we announced the spin summary
            if (Time.time < AccessibilityMod.suppressUIFeedbackUntil)
            {
                return;
            }

            // During power-up selection, PowerUpButton patch handles the announcement
            if (AccessibilityMod.previousGameState == GameState.UsePowerUps)
            {
                return;
            }

            // Don't announce UI feedback during slot execution (summarized at the end)
            if (AccessibilityMod.previousGameState == GameState.ExecutingSlots)
            {
                return;
            }

            AccessibilityMod.Speak(message, false);
        }
    }

    [HarmonyPatch(typeof(UIFeedbackManager), "PrintMessageToTitleDisplay")]
    public class UIFeedbackManager_PrintTitle_Patch
    {
        static void Postfix(string message)
        {
            if (string.IsNullOrEmpty(message)) return;

            MelonLogger.Msg($"[UIFeedback-Title] State: {AccessibilityMod.previousGameState} | Message: {message}");

            if (Time.time < AccessibilityMod.suppressUIFeedbackUntil)
            {
                return;
            }

            if (AccessibilityMod.previousGameState != GameState.ExecutingSlots &&
                AccessibilityMod.previousGameState != GameState.UsePowerUps &&
                AccessibilityMod.previousGameState != GameState.PlayerAttack &&
                AccessibilityMod.previousGameState != GameState.EncounterAttack)
            {
                AccessibilityMod.Speak(message, false);
            }
        }
    }

    // Game Select() methods that print the focused item's description to the message display.
    // Speak that print as an interrupting focus announcement instead of queueing it.
    public static class FocusPrint
    {
        public static void Enter() => AccessibilityMod.focusPrintDepth++;

        public static Exception Exit(Exception ex)
        {
            if (AccessibilityMod.focusPrintDepth > 0) AccessibilityMod.focusPrintDepth--;
            return ex;
        }
    }

    [HarmonyPatch(typeof(LevelSelectButton), "Select")]
    public class LevelSelectButton_Select_Patch
    {
        static void Prefix() => FocusPrint.Enter();
        static Exception Finalizer(Exception __exception) => FocusPrint.Exit(__exception);
    }

    [HarmonyPatch(typeof(EquipmentSelectionButton), "Select")]
    public class EquipmentSelectionButton_Select_Patch
    {
        static void Prefix() => FocusPrint.Enter();
        static Exception Finalizer(Exception __exception) => FocusPrint.Exit(__exception);
    }

    [HarmonyPatch(typeof(SlotSymbolInventoryIcon), "Select")]
    public class SlotSymbolInventoryIcon_Select_Patch
    {
        static void Prefix() => AccessibilityMod.suppressPrintDepth++;

        static Exception Finalizer(Exception __exception)
        {
            if (AccessibilityMod.suppressPrintDepth > 0) AccessibilityMod.suppressPrintDepth--;
            return __exception;
        }
    }

    // The mod announces upgrade shop options itself on focus change (with cost and status), so
    // the game's own description print (which also fires on mouse hover) is not spoken.
    [HarmonyPatch(typeof(UpgradeShopOption), "Select")]
    public class UpgradeShopOption_Select_Patch
    {
        static void Prefix() => AccessibilityMod.suppressPrintDepth++;

        static Exception Finalizer(Exception __exception)
        {
            if (AccessibilityMod.suppressPrintDepth > 0) AccessibilityMod.suppressPrintDepth--;
            return __exception;
        }
    }

    // Purchase feedback in the upgrade shop
    [HarmonyPatch(typeof(UpgradeShopOption), "Click")]
    public class UpgradeShopOption_Click_Patch
    {
        public struct Snapshot
        {
            public bool bought;
            public int coins;
            public string name;
        }

        static void Prefix(UpgradeShopOption __instance, out Snapshot __state)
        {
            __state = new Snapshot
            {
                bought = __instance.HasBeenBought,
                coins = Main.PlayerInventory != null ? Main.PlayerInventory.TotalCoins : 0,
                name = Traverse.Create(__instance).Field("displayName").GetValue<string>()
            };
            // "Not enough coins!" etc. should interrupt
            FocusPrint.Enter();
        }

        static void Postfix(UpgradeShopOption __instance, Snapshot __state)
        {
            if (Main.PlayerInventory == null) return;

            int coins = Main.PlayerInventory.TotalCoins;
            string coinsLeft = $"{AccessibilityMod.Money(coins)} left.";
            // Spoken in front of the next focused item (the game moves focus after buying)
            if (!__state.bought && __instance.HasBeenBought)
            {
                AccessibilityMod.SetFocusPrefix($"Bought {__state.name}. {coinsLeft}");
            }
            else if (coins < __state.coins)
            {
                AccessibilityMod.SetFocusPrefix(coinsLeft);
            }
        }

        static Exception Finalizer(Exception __exception) => FocusPrint.Exit(__exception);
    }

    // The wheels start spinning on their own; the game's first message ("press space to spin")
    // is misleading for a screen reader user. Space stops the wheels.
    [HarmonyPatch(typeof(SpinnerWheelManager), "HandleSpinningEnter")]
    public class SpinnerWheelManager_HandleSpinningEnter_Patch
    {
        static void Prefix()
        {
            AccessibilityMod.skipNextPrint = true;
            WheelStopAnnouncer.Reset();
        }

        static void Postfix() => AccessibilityMod.skipNextPrint = false;
    }

    // Announce the full power-up details on focus. The game's own print of the description is
    // suppressed so it isn't spoken a second time.
    [HarmonyPatch(typeof(PowerUpButton), "SelectButton")]
    public class PowerUpButton_SelectButton_Patch
    {
        static void Prefix(PowerUpButton __instance)
        {
            if (__instance != null && __instance.PowerUp != null)
            {
                PowerUp powerUp = __instance.PowerUp;
                string name = null;
                try { name = powerUp.displayNameLocalized?.GetLocalizedString(); } catch { }
                if (string.IsNullOrEmpty(name)) name = powerUp.displayName;

                string announcement = name + ". " + powerUp.GetDescription();
                var button = __instance.GetComponent<Button>();
                if (button != null && !button.interactable)
                {
                    announcement += ". Unavailable";
                }
                AccessibilityMod.SpeakFocus(announcement);
            }
            AccessibilityMod.suppressPrintDepth++;
        }

        static Exception Finalizer(Exception __exception)
        {
            if (AccessibilityMod.suppressPrintDepth > 0) AccessibilityMod.suppressPrintDepth--;
            return __exception;
        }
    }

    // Spinning feedback: lucky rolls and criticals
    [HarmonyPatch(typeof(UIFeedbackManager), "SpawnImagePopupWorldSpace")]
    public class UIFeedbackManager_SpawnImagePopup_Patch
    {
        static void Prefix(Sprite image)
        {
            var swm = Main.SpinnerWheelManager;
            if (swm != null && image != null && image == swm.luckyIcon)
            {
                WheelStopAnnouncer.lucky = true;
            }
        }
    }

    [HarmonyPatch(typeof(SpinnerWheelManager), "CriticalFeedback")]
    public class SpinnerWheelManager_CriticalFeedback_Patch
    {
        static void Postfix() => WheelStopAnnouncer.critical = true;
    }

    [HarmonyPatch(typeof(SpinnerWheelManager), "MegaCriticalFeedback")]
    public class SpinnerWheelManager_MegaCriticalFeedback_Patch
    {
        static void Postfix() => WheelStopAnnouncer.megaCritical = true;
    }

    [HarmonyPatch(typeof(StoryBeatManager), "TypeText")]
    public class StoryBeatManager_TypeText_Patch
    {
        static void Prefix(string fullText)
        {
            if (!string.IsNullOrEmpty(fullText))
            {
                AccessibilityMod.Speak(fullText, false);
            }
        }
    }

    [HarmonyPatch(typeof(UIManager), "ShowSafetyDialogue")]
    public class UIManager_ShowSafetyDialogue_Patch
    {
        static void Postfix(UIManager __instance)
        {
            var messageComponent = Traverse.Create(__instance).Field("safetyDialogueMessage").GetValue<TMPro.TextMeshProUGUI>();
            if (messageComponent == null) return;

            // Suppress the next button announcement and speak the dialog message
            AccessibilityMod.suppressNextButtonAnnouncement = true;
            string message = messageComponent.text;
            AccessibilityMod.SpeakImmediate(string.IsNullOrEmpty(message) ? "Quit the game?" : message);
        }
    }

    [HarmonyPatch(typeof(LevelSelectionManager), "ShowLevelSelectionScreen")]
    public class LevelSelectionManager_Show_Patch
    {
        static void Postfix()
        {
            AccessibilityMod.Speak("Select a level", false);
        }
    }

    [HarmonyPatch(typeof(EquipmentSelectionManager), "ShowEquipmentSelectionScreen")]
    public class EquipmentSelectionManager_Show_Patch
    {
        static void Postfix()
        {
            AccessibilityMod.Speak("Select your starting equipment", false);
        }
    }

    [HarmonyPatch(typeof(GameOverScreenUGUI), "ShowContinueButton")]
    public class GameOverScreenUGUI_ShowContinueButton_Patch
    {
        static void Prefix()
        {
            if (Main.ScoreManager == null) return;

            int finalScore = Main.ScoreManager.CurrentScore;
            int highscore = Main.ScoreManager.CurrentHighscore;
            int chipsEarned = Main.ScoreManager.ChipsEarnedThisRun;
            int totalChips = Main.PlayerInventory != null ? Main.PlayerInventory.Chips : 0;

            string announcement = string.Format(
                "Game Over. Final score: {0}. High score: {1}. Chips earned this run: {2}. Total chips: {3}. Press Enter to continue.",
                finalScore, highscore, chipsEarned, totalChips);

            // Queued so the death messages before it can finish
            AccessibilityMod.Speak(announcement, false);
        }
    }

    [HarmonyPatch(typeof(Slider), "Set", new Type[] { typeof(float), typeof(bool) })]
    public class Slider_Set_Patch
    {
        private static readonly Dictionary<Slider, float> lastAnnouncedValues = new Dictionary<Slider, float>();
        private const float ANNOUNCE_THRESHOLD = 0.05f; // Only announce if value changes by 5% or more

        static void Postfix(Slider __instance)
        {
            if (__instance == null || !__instance.gameObject.activeInHierarchy) return;
            if (EventSystem.current == null || EventSystem.current.currentSelectedGameObject != __instance.gameObject) return;

            float last;
            if (!lastAnnouncedValues.TryGetValue(__instance, out last) ||
                Mathf.Abs(last - __instance.value) >= ANNOUNCE_THRESHOLD * (__instance.maxValue - __instance.minValue))
            {
                AccessibilityMod.SpeakImmediate($"{AccessibilityMod.SliderPercent(__instance)}%");
                lastAnnouncedValues[__instance] = __instance.value;
            }
        }
    }

    [HarmonyPatch(typeof(Toggle), "Set", new Type[] { typeof(bool), typeof(bool) })]
    public class Toggle_Set_Patch
    {
        static void Postfix(Toggle __instance, bool value)
        {
            if (__instance == null || !__instance.gameObject.activeInHierarchy) return;

            if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject == __instance.gameObject)
            {
                AccessibilityMod.SpeakImmediate(value ? "On" : "Off");
            }
        }
    }
}
