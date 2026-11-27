using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using PrintWork.Core.ViewModels;

namespace PrintWork.Desktop.Controls
{
    public sealed class CardRowBucket
    {
        public CardRowBucket(IReadOnlyList<OrderRowItem> items, int columnsPerRow)
        {
            Items = items;
            ColumnsPerRow = columnsPerRow;
        }

        public IReadOnlyList<OrderRowItem> Items { get; }
        public int ColumnsPerRow { get; }
    }

    public sealed class CardRowProjectionAdapter
    {
        public ObservableCollection<CardRowBucket> Rows { get; } = new();

        public static int ComputeColumnsPerRow(double viewportWidth)
        {
            if (double.IsNaN(viewportWidth) || viewportWidth <= 0.0 || viewportWidth < 680.0)
            {
                return 1;
            }
            return viewportWidth <= 1040.0 ? 2 : 3;
        }

        public int Project(IReadOnlyList<OrderRowItem> orderedItems, int columnsPerRow, long? anchorOrderId = null)
        {
            int cols = Math.Max(1, Math.Min(3, columnsPerRow));
            Rows.Clear();
            if (orderedItems is null || orderedItems.Count == 0)
            {
                return -1;
            }

            int anchorRowIndex = -1;
            for (int i = 0; i < orderedItems.Count; i += cols)
            {
                int count = Math.Min(cols, orderedItems.Count - i);
                var slice = new List<OrderRowItem>(count);
                int rowIdx = Rows.Count;
                for (int j = 0; j < count; j++)
                {
                    OrderRowItem item = orderedItems[i + j];
                    slice.Add(item);
                    if (anchorOrderId.HasValue && item.Id == anchorOrderId.Value)
                    {
                        anchorRowIndex = rowIdx;
                    }
                }
                Rows.Add(new CardRowBucket(slice, cols));
            }

            if (anchorRowIndex < 0 && Rows.Count > 0)
            {
                anchorRowIndex = 0;
            }
            return anchorRowIndex;
        }
    }
}
