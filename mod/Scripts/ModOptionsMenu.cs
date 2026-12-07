// GENERATED from shared/ModOptionsMenu.cs by tools/sync-shared.ps1: edit the shared file, not this copy.
// Shared by every mod in this folder: edit shared/ModOptionsMenu.cs, then run
// tools/sync-shared.ps1, which copies it into each mod's Scripts with the mod's own namespace.
//
// In-game options for a script-only mod, without Harmony or an AssetBundle:
// - Options > Interface gets one entry per mod (its title) that opens the mod's own submenu.
//   MenuManager.PushMenu takes a menu object, so nothing has to be patched to reach it.
// - The submenu is a copy of the Interface menu, emptied, holding the mod's options.
// - The game has no generic option class: every option is its own class
//   (RadicalOptionsMenuOption_ShowDamageNumbers, ...). Each of ours is a copy of "Show damage
//   numbers" with its game script swapped for ours (same base class, RadicalMenuOption); the
//   serialized fields (label, value text, collider, effects) are carried over with JsonUtility.
// - Texts: Brazilian Portuguese when the game is in Portuguese, English otherwise.
//
// Usage, from the mod's IMod:
//   Init():   ModOptionsMenu.Register("Door Keeper", "Door Keeper", new[] {
//                 ModMenuOption.Toggle("Doors", "Portas", () => entry.Value, v => entry.Value = v), ... });
//   Update(): ModOptionsMenu.Update();
//
// Nothing here may use System.Reflection (the game refuses the whole mod): see CLAUDE.md.
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ChestKeeperOptions
{
    public sealed class ModMenuOption
    {
        public string English;
        public string Portuguese;
        // On/off option.
        public System.Func<bool> GetBool;
        public System.Action<bool> SetBool;
        // Option that cycles through a list of values.
        public float[] Values;
        public System.Func<float> GetValue;
        public System.Action<float> SetValue;
        public string FormatEnglish = "{0}";
        public string FormatPortuguese = "{0}";

        public bool IsToggle => GetBool != null;

        public static ModMenuOption Toggle(string english, string portuguese,
            System.Func<bool> get, System.Action<bool> set)
        {
            return new ModMenuOption { English = english, Portuguese = portuguese, GetBool = get, SetBool = set };
        }

        // format: "{0} tiles" / "{0} blocos"; the value is written with up to two decimals.
        public static ModMenuOption Choice(string english, string portuguese, float[] values,
            string formatEnglish, string formatPortuguese, System.Func<float> get, System.Action<float> set)
        {
            return new ModMenuOption
            {
                English = english, Portuguese = portuguese, Values = values, GetValue = get, SetValue = set,
                FormatEnglish = formatEnglish ?? "{0}", FormatPortuguese = formatPortuguese ?? "{0}",
            };
        }

        public string Label => ModOptionsMenu.Text(English, Portuguese);

        // Index of the listed value closest to the current one.
        public int CurrentIndex()
        {
            float current = GetValue();
            int best = 0;
            for (int i = 1; i < Values.Length; i++)
            {
                if (Mathf.Abs(Values[i] - current) < Mathf.Abs(Values[best] - current))
                {
                    best = i;
                }
            }
            return best;
        }

        public string ValueText()
        {
            float value = Values[CurrentIndex()];
            string number = value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            if (ModOptionsMenu.IsPortuguese())
            {
                number = number.Replace('.', ',');
            }
            return string.Format(ModOptionsMenu.Text(FormatEnglish, FormatPortuguese), number);
        }
    }

    public static class ModOptionsMenu
    {
        private sealed class Registration
        {
            public string TitleEnglish;
            public string TitlePortuguese;
            public ModMenuOption[] Options;
            public RadicalMenu Submenu;
            public string Title => Text(TitleEnglish, TitlePortuguese);
        }

        private static readonly List<Registration> Registrations = new List<Registration>();
        private static RadicalMenu _injectedInto;
        private static float _nextTry;
        private static int _failures;
        private const int MaxFailures = 3;

        public static void Register(string titleEnglish, string titlePortuguese, ModMenuOption[] options)
        {
            Registrations.Add(new Registration
            {
                TitleEnglish = titleEnglish, TitlePortuguese = titlePortuguese, Options = options,
            });
            _injectedInto = null; // add it on the next Update
        }

        public static bool IsPortuguese()
        {
            string language = Manager.prefs != null ? Manager.prefs.language : null;
            if (string.IsNullOrEmpty(language))
            {
                return false;
            }
            language = language.ToLowerInvariant();
            return language.StartsWith("pt") || language.Contains("portuguese");
        }

        // English unless the game is set to Portuguese.
        public static string Text(string english, string portuguese)
        {
            return IsPortuguese() && !string.IsNullOrEmpty(portuguese) ? portuguese : english;
        }

        // Call every frame from IMod.Update. Cheap: it only looks once a second until the menu exists.
        public static void Update()
        {
            if (Registrations.Count == 0 || _failures >= MaxFailures || UnityEngine.Time.unscaledTime < _nextTry)
            {
                return;
            }
            _nextTry = UnityEngine.Time.unscaledTime + 1f;
            try
            {
                if (Manager.main == null || Manager.menu == null)
                {
                    return;
                }
                RadicalMenu menu = Manager.menu.uiOptionsMenu;
                if (menu == null || menu == _injectedInto)
                {
                    return;
                }
                foreach (Registration registration in Registrations)
                {
                    Inject(menu, registration);
                }
                _injectedInto = menu;
            }
            catch (System.Exception e)
            {
                _failures++;
                Debug.LogWarning($"[ModOptionsMenu] could not add options ({_failures}/{MaxFailures}): {e}");
            }
        }

        private static void Inject(RadicalMenu uiMenu, Registration registration)
        {
            Transform uiScroll = uiMenu.transform.Find("Options/Scroll");
            if (uiScroll == null)
            {
                throw new System.Exception("UI options menu has no Options/Scroll");
            }
            RadicalMenuOption template = FindTemplate(uiMenu);
            if (template == null)
            {
                throw new System.Exception("no on/off option found in the UI options menu");
            }

            // The submenu: a copy of the Interface menu without its options.
            if (registration.Submenu != null)
            {
                Object.Destroy(registration.Submenu.gameObject);
            }
            GameObject submenuObject = Object.Instantiate(Manager.menu.uiOptionsMenuPrefab, uiMenu.transform.parent);
            submenuObject.SetActive(false);
            submenuObject.name = registration.TitleEnglish + " Options";
            RadicalMenu submenu = submenuObject.GetComponent<RadicalMenu>();
            registration.Submenu = submenu;
            Transform scroll = submenuObject.transform.Find("Options/Scroll");
            submenu.menuOptions.Clear();
            for (int i = scroll.childCount - 1; i >= 0; i--)
            {
                Object.DestroyImmediate(scroll.GetChild(i).gameObject);
            }

            foreach (ModMenuOption definition in registration.Options)
            {
                ModMenuValueOption option = Copy<ModMenuValueOption>(template, scroll, "Option " + definition.English);
                option.Definition = definition;
                option.isOnOffToggle = definition.IsToggle;
                Add(submenu, option);
            }

            ModMenuSubmenuOption entry = Copy<ModMenuSubmenuOption>(template, uiScroll, registration.TitleEnglish);
            entry.Target = submenu;
            entry.TitleEnglish = registration.TitleEnglish;
            entry.TitlePortuguese = registration.TitlePortuguese;
            entry.isOnOffToggle = false;
            Add(uiMenu, entry);

            Debug.Log($"[ModOptionsMenu] '{registration.Title}' added to '{uiMenu.name}' with {registration.Options.Length} options.");
        }

        // A copy of the template with its game script replaced by T, keeping its serialized fields.
        private static T Copy<T>(RadicalMenuOption template, Transform parent, string name) where T : RadicalMenuOption
        {
            GameObject copy = Object.Instantiate(template.gameObject, parent);
            copy.SetActive(false); // no Awake/Start until the fields are in place
            copy.name = name;
            RadicalMenuOption original = copy.GetComponent<RadicalMenuOption>();
            string fields = JsonUtility.ToJson(original);
            Object.DestroyImmediate(original);
            T option = copy.AddComponent<T>();
            JsonUtility.FromJsonOverwrite(fields, option);
            return option;
        }

        private static void Add(RadicalMenu menu, RadicalMenuOption option)
        {
            option.SetParentMenu(menu);
            menu.menuOptions.Add(option);
            option.gameObject.SetActive(true);
        }

        // The game's own "Show damage numbers" option (copies of it lose that script).
        private static RadicalMenuOption FindTemplate(RadicalMenu menu)
        {
            return menu.GetComponentInChildren<RadicalOptionsMenuOption_ShowDamageNumbers>(true);
        }

        public static void SetText(PugText text, string value, bool localize = false)
        {
            if (text == null)
            {
                return;
            }
            text.localize = localize;
            text.Render(value, false, false, true);
        }

        public static void SetTitle(RadicalMenu menu, string title)
        {
            foreach (string path in new[] { "Title/Title bigtext", "Title/Title bigtext shadow" })
            {
                Transform transform = menu.transform.Find(path);
                if (transform != null)
                {
                    SetText(transform.GetComponent<PugText>(), title);
                }
            }
        }
    }

    // One option of a mod's submenu: on/off, or a list of values. Same behaviour as the game's own
    // options (RadicalOptionsMenuOption_ShowDamageNumbers): activate or right goes forward, left back.
    public class ModMenuValueOption : RadicalMenuOption
    {
        [System.NonSerialized] public ModMenuOption Definition;

        private void Start()
        {
            Refresh();
        }

        public override void OnParentMenuActivation()
        {
            base.OnParentMenuActivation();
            Refresh(); // also picks up a language change or an edited config file
        }

        public override bool IsOn()
        {
            return Definition == null || !Definition.IsToggle || Definition.GetBool();
        }

        public override void OnActivated()
        {
            base.OnActivated();
            Step(1);
        }

        public override bool OnSkimRight()
        {
            Step(1);
            return true;
        }

        public override bool OnSkimLeft()
        {
            Step(-1);
            return true;
        }

        private void Step(int direction)
        {
            if (Definition == null)
            {
                return;
            }
            if (Definition.IsToggle)
            {
                Definition.SetBool(!Definition.GetBool());
            }
            else
            {
                int count = Definition.Values.Length;
                int index = (Definition.CurrentIndex() + direction + count) % count;
                Definition.SetValue(Definition.Values[index]);
            }
            Refresh();
        }

        private void Refresh()
        {
            if (Definition == null)
            {
                return;
            }
            ModOptionsMenu.SetText(labelText, Definition.Label);
            if (Definition.IsToggle)
            {
                ModOptionsMenu.SetText(valueText, Definition.GetBool() ? "on" : "off", true); // game's own text
            }
            else
            {
                ModOptionsMenu.SetText(valueText, Definition.ValueText());
            }
        }
    }

    // A mod's entry in Options > Interface: opens its submenu.
    public class ModMenuSubmenuOption : RadicalMenuOption
    {
        [System.NonSerialized] public RadicalMenu Target;
        [System.NonSerialized] public string TitleEnglish;
        [System.NonSerialized] public string TitlePortuguese;

        private string Title => ModOptionsMenu.Text(TitleEnglish, TitlePortuguese);

        private void Start()
        {
            Refresh();
        }

        public override void OnParentMenuActivation()
        {
            base.OnParentMenuActivation();
            Refresh();
        }

        public override void OnActivated()
        {
            base.OnActivated();
            if (Target != null)
            {
                ModOptionsMenu.SetTitle(Target, Title);
                Manager.menu.PushMenu(Target);
            }
        }

        private void Refresh()
        {
            ModOptionsMenu.SetText(labelText, Title);
            ModOptionsMenu.SetText(valueText, ">");
        }
    }
}
