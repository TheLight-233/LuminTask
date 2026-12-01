#if UNITY_EDITOR && UNITY_2022_2_OR_NEWER
using System;
using System.Collections.Generic;
using LuminThread.Interface;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace LuminThread.Unity
{
    internal sealed class LuminTaskMonitorWindow : EditorWindow
    {
        private enum SlotFilter { All, Pending, Completed, CompletedWithoutConsumer }

        private readonly List<int> _visible = new List<int>();
        private Dictionary<ulong, double> _firstSeen = new Dictionary<ulong, double>();
        private Dictionary<ulong, double> _nextFirstSeen = new Dictionary<ulong, double>();
        private LuminTaskSlotSnapshot[] _slots = Array.Empty<LuminTaskSlotSnapshot>();
        private int _count, _active;
        private double _sampleTime;
        private MultiColumnListView _list;
        private Label _summary;
        private Label _matchCount;
        private SlotFilter _filter;
        [SerializeField] private bool _autoRefresh = true;

        [MenuItem("Window/LuminTask/Task Monitor")]
        private static void Open()
        {
            var window = GetWindow<LuminTaskMonitorWindow>("LuminTask Monitor");
            window.minSize = new Vector2(495, 220);
        }

        private void OnEnable() => EditorApplication.update += OnEditorUpdate;
        private void OnDisable() => EditorApplication.update -= OnEditorUpdate;

        public void CreateGUI()
        {
            var toolbar = new Toolbar();
            toolbar.Add(new ToolbarButton(Refresh) { text = "Refresh" });
            var automatic = new ToolbarToggle { text = "Auto Refresh", value = _autoRefresh };
            automatic.RegisterValueChangedCallback(change =>
            {
                _autoRefresh = change.newValue;
                if (_autoRefresh) Refresh();
            });
            toolbar.Add(automatic);
            var filter = new ToolbarMenu { text = "All slots" };
            AddFilter(filter, "All slots", SlotFilter.All);
            AddFilter(filter, "Pending", SlotFilter.Pending);
            AddFilter(filter, "Completed", SlotFilter.Completed);
            AddFilter(filter, "Completed without consumer", SlotFilter.CompletedWithoutConsumer);
            toolbar.Add(filter);
            rootVisualElement.Add(toolbar);

            _summary = new Label();
            _summary.style.marginLeft = 6;
            _summary.style.marginTop = 6;
            _summary.style.whiteSpace = WhiteSpace.Normal;
            rootVisualElement.Add(_summary);

            _list = new MultiColumnListView
            {
                itemsSource = _visible,
                fixedItemHeight = 21,
                selectionType = SelectionType.None,
                showAlternatingRowBackgrounds = AlternatingRowBackground.ContentOnly
            };
            _list.style.flexGrow = 1;
            AddColumn("Slot", 55, (slot, _) => slot.SlotId.ToString());
            AddColumn("Generation", 110, (slot, _) => slot.Generation.ToString());
            AddColumn("Status", 88, (slot, _) => slot.Status.ToString());
            AddColumn("Consumer", 100, (slot, _) => slot.HasRegisteredConsumer ? "Registered" : "Unregistered");
            AddColumn("Observed for", 100, (_, elapsed) => $"{elapsed:0.0} s");
            rootVisualElement.Add(_list);

            _matchCount = new Label { tooltip = "Observed time starts at the first snapshot that saw this slot generation." };
            _matchCount.style.marginLeft = 6;
            rootVisualElement.Add(_matchCount);
            Refresh();
        }

        private void AddFilter(ToolbarMenu menu, string label, SlotFilter filter)
        {
            menu.menu.AppendAction(label, _ =>
            {
                _filter = filter;
                menu.text = label;
                ApplyFilter();
            }, _ => _filter == filter ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
        }

        private void AddColumn(string title, int width, Func<LuminTaskSlotSnapshot, double, string> format)
        {
            _list.columns.Add(new Column
            {
                title = title,
                width = width,
                stretchable = true,
                makeCell = () => new Label(),
                bindCell = (element, index) =>
                {
                    var slot = _slots[_visible[index]];
                    ((Label)element).text = format(slot, _sampleTime - _firstSeen[slot.Handle]);
                }
            });
        }

        private void OnEditorUpdate()
        {
            if (_autoRefresh && _list != null && EditorApplication.timeSinceStartup - _sampleTime >= 0.5)
                Refresh();
        }

        private void Refresh()
        {
            var storage = LuminTaskSource.GetStorageStatistics();
            EnsureCapacity(storage.ActiveSlots);
            _count = LuminTaskSource.CopyActiveSlots(_slots, out _active);
            if (_count < _active)
            {
                EnsureCapacity(_active);
                _count = LuminTaskSource.CopyActiveSlots(_slots, out _active);
            }

            _sampleTime = EditorApplication.timeSinceStartup;
            int pending = 0, completedWithoutConsumer = 0;
            _nextFirstSeen.Clear();
            for (int i = 0; i < _count; i++)
            {
                var slot = _slots[i];
                _nextFirstSeen.Add(slot.Handle, _firstSeen.TryGetValue(slot.Handle, out double since) ? since : _sampleTime);
                if (slot.Status == LuminTaskStatus.Pending) pending++;
                else if (!slot.HasRegisteredConsumer) completedWithoutConsumer++;
            }
            (_firstSeen, _nextFirstSeen) = (_nextFirstSeen, _firstSeen);

            _summary.text = $"Leased {_active:N0}   Pending {pending:N0}   Completed {_count - pending:N0}   Without consumer {completedWithoutConsumer:N0}\n" +
                $"Capacity {storage.BackedSlots:N0}   Peak {storage.PeakActiveSlots:N0}   Idle cache {(storage.IdleObjectBytes + storage.IdleIndexBytes) / 1024.0:0.0} KiB";
            ApplyFilter();
        }

        private void EnsureCapacity(int count)
        {
            if (_slots.Length < count)
                Array.Resize(ref _slots, Math.Min(short.MaxValue, Math.Max(count, Math.Max(32, _slots.Length * 2))));
        }

        private void ApplyFilter()
        {
            _visible.Clear();
            for (int i = 0; i < _count; i++)
            {
                var slot = _slots[i];
                bool pending = slot.Status == LuminTaskStatus.Pending;
                if (_filter == SlotFilter.All || (_filter == SlotFilter.Pending && pending) ||
                    (!pending && (_filter == SlotFilter.Completed ||
                        (_filter == SlotFilter.CompletedWithoutConsumer && !slot.HasRegisteredConsumer))))
                    _visible.Add(i);
            }
            _matchCount.text = $"Showing {_visible.Count:N0} of {_active:N0} leased slots" +
                (_count < _active ? $" ({_count:N0} sampled)" : "");
            _list.RefreshItems();
        }
    }
}
#endif
