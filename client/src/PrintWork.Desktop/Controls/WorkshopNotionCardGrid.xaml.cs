using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Controls
{
    public partial class WorkshopNotionCardGrid : UserControl
    {
        private readonly ContentControl[] _laneHosts;
        private bool _projecting;
        private ListBox? _activeList;
        private WorkshopKanbanCard? _pressedCard;
        private bool _deferSingleSelection;
        private Point _pressPoint;
        private IReadOnlyList<WorkshopKanbanCard>? _draggedCards;

        public WorkshopNotionCardGrid()
        {
            InitializeComponent();
            _laneHosts = new[] { SyncLane, ReadyLane, DoneLane, CancelledLane };
        }

        public event EventHandler? SelectionChanged;
        public event EventHandler<WorkshopKanbanCard>? OpenFileRequested;
        public event EventHandler<IReadOnlyList<WorkshopKanbanCard>>? CompletionRequested;
        public event EventHandler<WorkshopKanbanCard>? PinRequested;
        public event Action<WorkshopKanbanCard, WorkshopKanbanCard, bool>? PinMoveRequested;
        public event EventHandler<string>? LaneToggleRequested;
        public event EventHandler<string>? GroupToggleRequested;
        public event EventHandler? InvalidDrop;

        public IReadOnlyList<WorkshopKanbanLane> Lanes { get; private set; } = Array.Empty<WorkshopKanbanLane>();
        public IReadOnlyList<WorkshopKanbanCard> SelectedCards { get; private set; } = Array.Empty<WorkshopKanbanCard>();
        public WorkshopKanbanCard? ActiveCard { get; private set; }

        public void SetLanes(IReadOnlyList<WorkshopKanbanLane> lanes, long? activeOrderId)
        {
            var previousIds = new HashSet<long>(SelectedCards.Select(card => card.Order.Id));
            long? previousActive = ActiveCard?.Order.Id;
            long? preferredActiveId = previousActive ?? activeOrderId;
            var selectedIds = new HashSet<long>(previousIds);
            if (selectedIds.Count == 0 && activeOrderId.HasValue)
            {
                selectedIds.Add(activeOrderId.Value);
            }

            _projecting = true;
            try
            {
                Lanes = lanes;
                for (int i = 0; i < _laneHosts.Length; i++)
                {
                    _laneHosts[i].Content = lanes[i];
                }
                UpdateLaneWidths();
                UpdateLayout();

                ListBox[] lists = Descendants<ListBox>(Board).Where(list => list.IsVisible).ToArray();
                foreach (ListBox list in lists)
                {
                    list.UnselectAll();
                }
                _activeList = lists.FirstOrDefault(list => list.Items.OfType<WorkshopKanbanCard>()
                    .Any(card => card.Order.Id == preferredActiveId && selectedIds.Contains(card.Order.Id)))
                    ?? lists.FirstOrDefault(list => list.Items.OfType<WorkshopKanbanCard>()
                        .Any(card => selectedIds.Contains(card.Order.Id)));
                if (_activeList is { } activeList)
                {
                    foreach (WorkshopKanbanCard card in activeList.Items.OfType<WorkshopKanbanCard>()
                        .Where(card => selectedIds.Contains(card.Order.Id)))
                    {
                        activeList.SelectedItems.Add(card);
                    }
                }
                ReadSelection(preferredActiveId);
            }
            finally
            {
                _projecting = false;
            }
            if (previousActive != ActiveCard?.Order.Id || !previousIds.SetEquals(SelectedCards.Select(card => card.Order.Id)))
            {
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void ClearSelection()
        {
            _activeList?.UnselectAll();
        }

        private void OnBoardSizeChanged(object sender, SizeChangedEventArgs e) => UpdateLaneWidths();

        private void UpdateLaneWidths()
        {
            if (Lanes.Count != 4 || Board is null || BoardScroll is null)
            {
                return;
            }
            double expandedWidth = (double)FindResource("OrderBoardColumnMinWidth");
            double minWidth = 0;
            for (int i = 0; i < Lanes.Count; i++)
            {
                bool collapsed = Lanes[i].IsCollapsed;
                ColumnDefinition column = Board.ColumnDefinitions[i];
                column.MinWidth = collapsed ? 38 : expandedWidth;
                column.Width = collapsed ? new GridLength(38) : new GridLength(1, GridUnitType.Star);
                minWidth += column.MinWidth;
            }
            Board.Width = Math.Max(minWidth, BoardScroll.ViewportWidth);
        }

        private void OnLaneSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_projecting || sender is not ListBox list)
            {
                return;
            }

            _projecting = true;
            try
            {
                foreach (object group in list.SelectedItems.OfType<WorkshopKanbanGroup>().ToArray())
                {
                    list.SelectedItems.Remove(group);
                }
                if (_activeList != list && list.SelectedItems.Count > 0)
                {
                    _activeList?.UnselectAll();
                    _activeList = list;
                }
                ReadSelection(e.AddedItems.OfType<WorkshopKanbanCard>().LastOrDefault()?.Order.Id);
            }
            finally
            {
                _projecting = false;
            }
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ReadSelection(long? activeOrderId)
        {
            SelectedCards = _activeList?.SelectedItems.OfType<WorkshopKanbanCard>().ToArray() ?? Array.Empty<WorkshopKanbanCard>();
            ActiveCard = SelectedCards.FirstOrDefault(card => card.Order.Id == activeOrderId) ?? SelectedCards.LastOrDefault();
        }

        private void OnLaneClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: WorkshopKanbanLane lane })
            {
                LaneToggleRequested?.Invoke(this, lane.Key);
            }
        }

        private void OnGroupClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: WorkshopKanbanGroup group })
            {
                GroupToggleRequested?.Invoke(this, group.Key);
            }
        }

        private void OnPinClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: WorkshopKanbanCard card })
            {
                PinRequested?.Invoke(this, card);
            }
        }

        private void OnOpenClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: WorkshopKanbanCard { IsReady: true } card })
            {
                OpenFileRequested?.Invoke(this, card);
            }
        }

        private void OnCompleteClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: WorkshopKanbanCard { CanComplete: true } card })
            {
                CompletionRequested?.Invoke(this, new[] { card });
            }
        }

        private void OnLaneKeyDown(object sender, KeyEventArgs e)
        {
            if (ActiveCard is not { IsPinned: true } card || sender is not ListBox list ||
                Keyboard.Modifiers != ModifierKeys.Alt || e.SystemKey is not (Key.Up or Key.Down))
            {
                return;
            }
            WorkshopKanbanCard[] pins = list.Items.OfType<WorkshopKanbanCard>().Where(item => item.IsPinned).ToArray();
            int next = Array.IndexOf(pins, card) + (e.SystemKey == Key.Up ? -1 : 1);
            if (next >= 0 && next < pins.Length)
            {
                PinMoveRequested?.Invoke(card, pins[next], e.SystemKey == Key.Down);
            }
            e.Handled = true;
        }

        private void OnLaneMouseDown(object sender, MouseButtonEventArgs e)
        {
            _pressedCard = Ancestor<ButtonBase>(e.OriginalSource as DependencyObject) is null
                ? CardAt(e.OriginalSource) : null;
            _pressPoint = e.GetPosition(this);
            _deferSingleSelection = _pressedCard is { } card && Keyboard.Modifiers == ModifierKeys.None &&
                SelectedCards.Count > 1 && SelectedCards.Contains(card);
            e.Handled |= _deferSingleSelection;
        }

        private void OnLaneMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_deferSingleSelection && sender is ListBox list && _pressedCard is { } card &&
                ReferenceEquals(CardAt(e.OriginalSource), card))
            {
                foreach (WorkshopKanbanCard other in SelectedCards.Where(selected => selected != card))
                {
                    list.SelectedItems.Remove(other);
                }
                e.Handled = true;
            }
            _pressedCard = null;
            _deferSingleSelection = false;
        }

        private void OnLaneMouseMove(object sender, MouseEventArgs e)
        {
            if (_pressedCard is not { } card || e.LeftButton != MouseButtonState.Pressed)
            {
                _pressedCard = null;
                _deferSingleSelection = false;
                return;
            }
            Point position = e.GetPosition(this);
            if (Math.Abs(position.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _pressedCard = null;
            _deferSingleSelection = false;
            IReadOnlyList<WorkshopKanbanCard> cards = SelectedCards.Count > 1 &&
                SelectedCards.Any(selected => selected.Order.Id == card.Order.Id) ? SelectedCards : new[] { card };
            if (cards.Count == 1 && card.IsPinned || cards.All(item => item.CanComplete))
            {
                _draggedCards = cards;
                try
                {
                    DragDrop.DoDragDrop(this, new DataObject(typeof(WorkshopNotionCardGrid), this), DragDropEffects.Move);
                }
                finally
                {
                    _draggedCards = null;
                }
            }
        }

        private void OnLaneDragOver(object sender, DragEventArgs e)
        {
            if (sender is not Border { DataContext: WorkshopKanbanLane lane } border)
            {
                return;
            }
            bool valid = CanDrop(e, lane, CardAt(e.OriginalSource));
            e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
            border.BorderBrush = (Brush)FindResource(valid ? "ResizeAccentBrush" : "StampAlertBrush");
            e.Handled = true;
            if (!valid && _draggedCards is not null)
            {
                InvalidDrop?.Invoke(this, EventArgs.Empty);
            }
        }

        private void OnLaneDragLeave(object sender, DragEventArgs e)
        {
            if (sender is Border border)
            {
                border.SetResourceReference(Border.BorderBrushProperty, "HairlineBorderBrush");
            }
        }

        private void OnLaneDrop(object sender, DragEventArgs e)
        {
            OnLaneDragLeave(sender, e);
            WorkshopKanbanCard? target = CardAt(e.OriginalSource);
            if (sender is not Border { DataContext: WorkshopKanbanLane lane } ||
                _draggedCards is not { } cards || !CanDrop(e, lane, target))
            {
                return;
            }
            if (target is not null && CanReorder(cards, target))
            {
                ListBoxItem? container = Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject);
                bool after = container is not null && e.GetPosition(container).Y > container.ActualHeight / 2;
                PinMoveRequested?.Invoke(cards[0], target, after);
            }
            else
            {
                CompletionRequested?.Invoke(this, cards);
            }
            e.Handled = true;
        }

        private bool CanDrop(DragEventArgs e, WorkshopKanbanLane lane, WorkshopKanbanCard? target)
        {
            return _draggedCards is { } cards && ReferenceEquals(e.Data.GetData(typeof(WorkshopNotionCardGrid)), this) &&
                (target is not null && CanReorder(cards, target) || lane.Key == WorkshopKanbanProjector.Done &&
                    cards.All(card => card.CanComplete && (card.IsReady || card.IsWaitingForFile)));
        }

        private static bool CanReorder(IReadOnlyList<WorkshopKanbanCard> cards, WorkshopKanbanCard target) =>
            cards.Count == 1 && cards[0].IsPinned && target.IsPinned &&
            cards[0].Lane == target.Lane && cards[0].Order.Id != target.Order.Id;

        private static WorkshopKanbanCard? CardAt(object source) =>
            Ancestor<ListBoxItem>(source as DependencyObject)?.DataContext as WorkshopKanbanCard;

        private static T? Ancestor<T>(DependencyObject? item) where T : DependencyObject
        {
            for (DependencyObject? node = item; node is not null;
                 node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            {
                if (node is T match)
                {
                    return match;
                }
            }
            return null;
        }

        private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T match)
                {
                    yield return match;
                }
                foreach (T nested in Descendants<T>(child))
                {
                    yield return nested;
                }
            }
        }
    }
}
