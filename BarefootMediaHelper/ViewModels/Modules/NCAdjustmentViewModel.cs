using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

using Microsoft.Win32;

using MahApps.Metro.Controls.Dialogs;

using Xlfdll.Windows.Presentation;

namespace BarefootMediaHelper
{
    public class NCAdjustmentsViewModel : ViewModelBase
    {
        public NCAdjustmentsViewModel(MainViewModel mainViewModel)
        {
            this.MainViewModel = mainViewModel;

            this.Adjustments = new ObservableCollection<NCAdjustment>();
            this.AdjustmentType = NCAdjustmentType.InsertClip;
        }

        public MainViewModel MainViewModel { get; }

        private String _sourceFileName;
        private NCAdjustmentType _adjustmentType;
        private String _newClipFileName;
        private String _outputFileName;
        private Int32 _selectedAdjustmentIndex;
        private TimeSpan _startPosition;
        private TimeSpan _endPosition;

        public String SourceFileName
        {
            get => _sourceFileName;
            set => SetField(ref _sourceFileName, value);
        }
        public NCAdjustmentType AdjustmentType
        {
            get => _adjustmentType;
            set => SetField(ref _adjustmentType, value);
        }
        public String NewClipFileName
        {
            get => _newClipFileName;
            set => SetField(ref _newClipFileName, value);
        }
        public String OutputFileName
        {
            get => _outputFileName;
            set => SetField(ref _outputFileName, value);
        }
        public Int32 SelectedAdjustmentIndex
        {
            get => _selectedAdjustmentIndex;
            set => SetField(ref _selectedAdjustmentIndex, value);
        }
        public TimeSpan StartPosition
        {
            get => _startPosition;
            set => SetField(ref _startPosition, value);
        }
        public TimeSpan EndPosition
        {
            get => _endPosition;
            set => SetField(ref _endPosition, value);
        }

        public ObservableCollection<NCAdjustment> Adjustments { get; }

        public RelayCommand<Object> BrowseSourceFileCommand
            => new RelayCommand<Object>
            (
                delegate
                {
                    OpenFileDialog dialog = new OpenFileDialog()
                    {
                        Filter = "Supported Formats (*.mp4;*.flv;*.mkv;*.avi)|*.mp4;*.flv;*.mkv;*.avi|All Files (*.*)|*.*",
                        InitialDirectory = String.IsNullOrEmpty(this.SourceFileName)
                            ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                            : String.Empty,
                        FileName = this.SourceFileName
                    };

                    if (dialog.ShowDialog() == true)
                    {
                        this.SourceFileName = dialog.FileName;
                    }
                }
            );
        public RelayCommand<Object> BrowseOutputFileCommand
            => new RelayCommand<Object>
            (
                delegate
                {
                    SaveFileDialog dialog = new SaveFileDialog()
                    {
                        Filter = "Supported Formats (*.mp4;*.flv;*.mkv;*.avi)|*.mp4;*.flv;*.mkv;*.avi|All Files (*.*)|*.*",
                        InitialDirectory = String.IsNullOrEmpty(this.OutputFileName)
                            ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                            : String.Empty,
                        FileName = this.OutputFileName
                    };

                    if (dialog.ShowDialog() == true)
                    {
                        this.OutputFileName = dialog.FileName;
                    }
                }
            );

        public RelayCommand<Object> BrowseNewClipFileCommand
            => new RelayCommand<Object>
            (
                delegate
                {
                    OpenFileDialog dialog = new OpenFileDialog()
                    {
                        Filter = "Supported Formats (*.mp4;*.flv;*.mkv;*.avi)|*.mp4;*.flv;*.mkv;*.avi|All Files (*.*)|*.*",
                        InitialDirectory = String.IsNullOrEmpty(this.NewClipFileName)
                            ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                            : String.Empty,
                        FileName = this.NewClipFileName
                    };

                    if (dialog.ShowDialog() == true)
                    {
                        this.NewClipFileName = dialog.FileName;
                    }
                }
            );
        public RelayCommand<Object> AddAdjustmentCommand
            => new RelayCommand<Object>
            (
                delegate
                {
                    switch (this.AdjustmentType)
                    {
                        case NCAdjustmentType.InsertClip:
                            {
                                NCInsertClipAdjustment adjustment = new NCInsertClipAdjustment
                                (
                                    this.AdjustmentType,
                                    this.StartPosition,
                                    this.NewClipFileName
                                );

                                this.Adjustments.Add(adjustment);

                                break;
                            }
                        case NCAdjustmentType.RemoveRange:
                            {
                                NCRemoveRangeAdjustment adjustment = new NCRemoveRangeAdjustment
                                (
                                    this.AdjustmentType,
                                    this.StartPosition,
                                    this.EndPosition
                                );

                                this.Adjustments.Add(adjustment);

                                break;
                            }
                        default:
                            throw new NotSupportedException("Invalid adjustment type");
                    }
                },
                delegate
                {
                    switch (this.AdjustmentType)
                    {
                        case NCAdjustmentType.InsertClip:
                            return !String.IsNullOrEmpty(this.NewClipFileName);
                        case NCAdjustmentType.RemoveRange:
                            return this.EndPosition > this.StartPosition;
                        default:
                            return false;
                    }
                }
            );
        public RelayCommand<Object> RemoveAdjustmentCommand
            => new RelayCommand<Object>
            (
                delegate
                {
                    this.Adjustments.RemoveAt(this.SelectedAdjustmentIndex);
                },
                delegate
                {
                    return this.Adjustments.Count > 0 && this.SelectedAdjustmentIndex >= 0;
                }
            );
        public RelayCommand<Object> ClearAdjustmentCommand
            => new RelayCommand<Object>
            (
                delegate
                {
                    this.SelectedAdjustmentIndex = -1;
                    this.Adjustments.Clear();
                },
                delegate
                {
                    return this.Adjustments.Count > 0;
                }
            );

        public RelayCommand<Object> StartCommand
            => new RelayCommand<Object>
            (
                async delegate
                {
                    this.MainViewModel.IsBusy = true;

                    ProgressDialogController controller = await this.MainViewModel.DialogCoordinator.ShowProgressAsync
                        (this.MainViewModel, String.Empty, "Processing...");

                    controller.SetIndeterminate();

                    try
                    {
                        if (!File.Exists(this.SourceFileName))
                        {
                            throw new FileNotFoundException($"File not found: {this.SourceFileName}");
                        }

                        await NCAdjustmentHelper.ExecuteNCAdjustments
                            (this.SourceFileName, this.OutputFileName, this.Adjustments);

                        await controller.CloseAsync();

                        await this.MainViewModel.DialogCoordinator.ShowMessageAsync
                            (this.MainViewModel, String.Empty, "Operation completed.");
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(App.Current.MainWindow, ex.Message, App.Current.MainWindow.Title, MessageBoxButton.OK, MessageBoxImage.Error);

                        await controller.CloseAsync();
                    }

                    this.MainViewModel.IsBusy = false;
                },
                delegate
                {
                    return !String.IsNullOrEmpty(this.SourceFileName)
                        && !String.IsNullOrEmpty(this.OutputFileName)
                        && this.Adjustments.Count > 0;
                }
            );

        private const String TimeSpanFormat = @"h\:mm\:ss";
    }
}