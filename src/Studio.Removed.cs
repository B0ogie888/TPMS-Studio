using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        Preview.RemovedPart[] removedParts;
        bool inspectingRemoved;

        void SetupRemovedInspector()
        {
            var list = Find<ListBox>("RemovedList");
            Find<Button>("RemovedOpen").Click += delegate { OpenRemovedInspector(); };
            Find<Button>("RemovedClose").Click += delegate { CloseRemovedInspector(); };
            Find<Button>("RemovedAll").Click += delegate {
                if (list.SelectedIndex == -1) preview.FrameRemoved(false);
                else list.SelectedIndex = -1;
            };
            Find<Button>("RemovedOverview").Click += delegate { preview.FrameRemoved(false); };
            Find<Button>("RemovedFocus").Click += delegate { preview.FrameRemoved(true); };
            list.SelectionChanged += delegate { if (inspectingRemoved) UpdateRemovedSelection(); };
            list.SizeChanged += delegate(object sender,SizeChangedEventArgs e) {
                if (!e.HeightChanged || !inspectingRemoved || list.SelectedItem == null) return;
                list.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(delegate {
                    if (inspectingRemoved && list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
                }));
            };
            list.MouseDoubleClick += delegate(object sender,MouseButtonEventArgs e) {
                var row = ItemsControl.ContainerFromElement(list,e.OriginalSource as DependencyObject) as ListBoxItem;
                if (row == null) return;
                preview.FrameRemoved(true); e.Handled=true;
            };
            list.PreviewKeyDown += delegate(object sender,KeyEventArgs e) {
                if (e.Key == Key.Enter && list.SelectedIndex >= 0) { preview.FrameRemoved(true); e.Handled=true; }
            };
        }

        void SetRemovedResult(Preview.Scene scene)
        {
            if (scene == null || scene.Removed == null) return;
            removedParts = scene.Removed.Parts;
            var open = Find<Button>("RemovedOpen");
            open.Content = String.Format(Ru,"Посмотреть исключённые тела · {0}",removedParts.Length);
            open.Visibility = Visibility.Visible;
        }

        void OpenRemovedInspector()
        {
            if (inspectingRemoved || removedParts == null || stale || job != null) return;
            ClosePoreInspector();
            ClosePathInspector();
            inspectingRemoved=true;
            var list=Find<ListBox>("RemovedList");
            list.ItemsSource=removedParts; list.SelectedIndex=-1;
            Find<TextBlock>("RemovedHeading").Text=String.Format(Ru,"Исключённые тела · {0}",removedParts.Length);
            Find<ScrollViewer>("ParameterScroll").Visibility=Visibility.Collapsed;
            Find<Grid>("RemovedInspector").Visibility=Visibility.Visible;
            Find<Border>("GradeReportPanel").Visibility=Visibility.Collapsed;
            preview.BeginRemovedView();
            UpdateRemovedSelection();
            Find<Button>("RemovedClose").Focus();
        }

        void UpdateRemovedSelection()
        {
            var part=Find<ListBox>("RemovedList").SelectedItem as Preview.RemovedPart;
            preview.ShowRemoved(part);
            Find<Button>("RemovedFocus").IsEnabled=Find<Button>("RemovedOverview").IsEnabled=part!=null;
            string detail="Выберите тело из списка, чтобы увидеть его положение и приблизить.";
            if(part!=null)
            {
                var lo=part.Minimum; var hi=part.Maximum;
                detail=String.Format(Ru,"Центр габаритов тела №{0}, мм\nX {1:G6}   Y {2:G6}   Z {3:G6}\nРазмеры, мм   {4:G4} × {5:G4} × {6:G4}",
                    part.Id,(lo.X+hi.X)/2,(lo.Y+hi.Y)/2,(lo.Z+hi.Z)/2,hi.X-lo.X,hi.Y-lo.Y,hi.Z-lo.Z);
            }
            Find<TextBlock>("RemovedDetail").Text=detail;
        }

        void CloseRemovedInspector()
        {
            if (!inspectingRemoved) return;
            inspectingRemoved=false;
            preview.EndRemovedView();
            Find<Grid>("RemovedInspector").Visibility=Visibility.Collapsed;
            Find<ScrollViewer>("ParameterScroll").Visibility=Visibility.Visible;
            Find<Border>("GradeReportPanel").Visibility=Visibility.Visible;
            Find<ListBox>("RemovedList").ItemsSource=null;
            Find<Button>("RemovedOpen").Focus();
        }

        void ClearRemovedResult()
        {
            CloseRemovedInspector();
            removedParts=null;
            Find<Button>("RemovedOpen").Visibility=Visibility.Collapsed;
            preview.ClearRemoved();
        }
    }
}
