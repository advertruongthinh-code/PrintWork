using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using GongSolutions.Wpf.DragDrop;
using PrintWork.Core.ViewModels;

namespace PrintWork.Desktop.Views
{
    internal enum OfficeDropMode
    {
        CreateDraftFromDropzone = 0,
        ReplaceFileFromDropzone = 1,
    }

    internal sealed class OfficeDragDropHandler : IDropTarget
    {
        private readonly OfficeDropMode _mode;
        private readonly Func<bool>? _canReplaceFile;
        private readonly Func<IReadOnlyList<string>, System.Threading.Tasks.Task> _onDropCreateDrafts;
        private readonly Func<string, System.Threading.Tasks.Task> _onDropReplaceFile;

        public OfficeDragDropHandler(
            OfficeDropMode mode,
            Func<bool>? canReplaceFile,
            Func<IReadOnlyList<string>, System.Threading.Tasks.Task> onDropCreateDrafts,
            Func<string, System.Threading.Tasks.Task> onDropReplaceFile)
        {
            _mode = mode;
            _canReplaceFile = canReplaceFile;
            _onDropCreateDrafts = onDropCreateDrafts;
            _onDropReplaceFile = onDropReplaceFile;
        }

        public void DragEnter(IDropInfo dropInfo)
        {
        }

        public void DragLeave(IDropInfo dropInfo)
        {
        }

        public void DropHint(IDropHintInfo dropHintInfo)
        {
        }

        public void DragOver(IDropInfo dropInfo)
        {
            List<DropzoneRowItem> files = ExtractReadyDropzoneItems(dropInfo.Data);
            if (files.Count == 0)
            {
                dropInfo.Effects = DragDropEffects.None;
                return;
            }

            if (_mode == OfficeDropMode.ReplaceFileFromDropzone)
            {
                bool allowed = files.Count == 1 && (_canReplaceFile?.Invoke() ?? false);
                dropInfo.Effects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
                if (allowed)
                {
                    dropInfo.DropTargetAdorner = DropTargetAdorners.Highlight;
                }
                return;
            }

            dropInfo.Effects = DragDropEffects.Copy;
            dropInfo.DropTargetAdorner = DropTargetAdorners.Highlight;
        }

        public async void Drop(IDropInfo dropInfo)
        {
            try
            {
                List<DropzoneRowItem> files = ExtractReadyDropzoneItems(dropInfo.Data);
                if (files.Count == 0)
                {
                    return;
                }

                if (_mode == OfficeDropMode.ReplaceFileFromDropzone)
                {
                    if (_canReplaceFile?.Invoke() == true)
                    {
                        await _onDropReplaceFile(files[0].RelPath);
                    }
                    return;
                }

                List<string> relPaths = files.Select(f => f.RelPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                await _onDropCreateDrafts(relPaths);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, PrintWork.Desktop.Resources.DesktopLocalizationProvider.Instance.Get(PrintWork.Core.Contracts.LocalizationKeys.AppTitle), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static List<DropzoneRowItem> ExtractReadyDropzoneItems(object? data)
        {
            var result = new List<DropzoneRowItem>();
            if (data is DropzoneRowItem single)
            {
                if (single.IsSelectableForDraft)
                {
                    result.Add(single);
                }
                return result;
            }

            if (data is IEnumerable enumerable and not string)
            {
                foreach (object? item in enumerable)
                {
                    if (item is DropzoneRowItem dz && dz.IsSelectableForDraft)
                    {
                        result.Add(dz);
                    }
                }
            }
            return result;
        }
    }
}
