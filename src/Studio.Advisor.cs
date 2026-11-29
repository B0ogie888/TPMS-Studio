using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        FrameworkElement advisorReturnFocus;

        sealed class AdvisorRow
        {
            public ComparisonCase Comparison { get; set; }
            public string Families { get { return String.Join(", ", Comparison.Families.Select(Catalog.Name)); } }
            public override string ToString() { return Comparison.Task + ". " + Families; }
        }

        sealed class MeasureRow
        {
            public string Name { get; private set; }
            public string Amount { get; private set; }
            public GridLength Filled { get; private set; }
            public GridLength Remaining { get; private set; }
            public bool IsReference { get; private set; }

            public MeasureRow(string name, double value, double maximum, bool isReference = false)
            {
                Name = name;
                Amount = value.ToString("0.####",Ru);
                Filled = new GridLength(value,GridUnitType.Star);
                Remaining = new GridLength(maximum - value,GridUnitType.Star);
                IsReference = isReference;
            }
        }

        void SetupAdvisor()
        {
            Find<Button>("OpenAdvisor").Click += (sender,e) => OpenAdvisor((Button)sender);
            Find<Button>("CatalogAdvisor").Click += (sender,e) => OpenAdvisor((Button)sender);
            Find<Button>("AdvisorBack").Click += delegate { CloseAdvisor(); };
            var groups = Find<ListBox>("AdvisorGroups");
            groups.ItemsSource = StructureAdvisor.Groups;
            groups.SelectionChanged += delegate { PopulateAdvisorCases(); };
            Find<ListBox>("AdvisorCases").SelectionChanged += delegate { ShowAdvisorComparison(); };
            Find<ComboBox>("AdvisorFamily").SelectionChanged += delegate { UpdateAdvisorAction(); };
            Find<Button>("AdvisorApply").Click += delegate { ApplyAdvisorFamily(); };
            Find<Button>("AdvisorSource").Click += delegate
            {
                var comparison = Find<StackPanel>("AdvisorDetail").DataContext as ComparisonCase;
                if (comparison == null) return;
                try { Process.Start(new ProcessStartInfo(comparison.SourceUrl) { UseShellExecute = true }); }
                catch (Exception e) { MessageBox.Show(Window,e.Message,"Открыть первоисточник",MessageBoxButton.OK,MessageBoxImage.Information); }
            };
        }

        void OpenAdvisor(FrameworkElement returnTo)
        {
            if (importJob != null) return;
            var groups = Find<ListBox>("AdvisorGroups");
            string initial = Group == Catalog.All ? (string)groups.SelectedItem ?? Catalog.Mechanics : Group;
            groups.SelectedItem = initial;
            UpdateAdvisorAction();
            advisorReturnFocus = returnTo;
            Window.AllowDrop = false;
            Find<Grid>("EditorPage").Visibility = Visibility.Collapsed;
            Find<Grid>("AdvisorPage").Visibility = Visibility.Visible;
            groups.UpdateLayout();
            var selected = groups.ItemContainerGenerator.ContainerFromItem(initial) as ListBoxItem;
            if (selected != null) selected.Focus();
        }

        void CloseAdvisor()
        {
            Find<Grid>("AdvisorPage").Visibility = Visibility.Collapsed;
            Find<Grid>("EditorPage").Visibility = Visibility.Visible;
            Window.AllowDrop = true;
            if (advisorReturnFocus != null && advisorReturnFocus.IsVisible) advisorReturnFocus.Focus();
            else Find<Button>("OpenAdvisor").Focus();
            advisorReturnFocus = null;
        }

        void PopulateAdvisorCases()
        {
            string group = (string)Find<ListBox>("AdvisorGroups").SelectedItem;
            if (group == null) return;
            var cases = Find<ListBox>("AdvisorCases");
            cases.ItemsSource = StructureAdvisor.ForGroup(group).Select(c => new AdvisorRow { Comparison = c }).ToArray();
            cases.SelectedIndex = 0;
            cases.ScrollIntoView(cases.SelectedItem);
        }

        void ShowAdvisorComparison()
        {
            var row = Find<ListBox>("AdvisorCases").SelectedItem as AdvisorRow;
            if (row == null) return;
            var item = row.Comparison;
            Find<StackPanel>("AdvisorDetail").DataContext = item;
            Find<ScrollViewer>("AdvisorDetailScroll").ScrollToTop();
            var family = Find<ComboBox>("AdvisorFamily");
            family.ItemsSource = item.Families.Select(k => new KeyValuePair<SurfaceKind,string>(k,Catalog.Name(k))).ToArray();
            family.SelectedIndex = 0;
            bool measured = item.Values.Length > 0;
            Find<Border>("AdvisorChart").Visibility = Visible(measured);
            var measures = Find<ItemsControl>("AdvisorMeasures");
            if (!measured) { measures.ItemsSource = null; return; }
            double maximum = item.ScaleMaximum ?? Math.Max(item.Values.Max(),item.ReferenceValue.GetValueOrDefault());
            var bars = item.Values.Select((value,index) =>
                new MeasureRow(Catalog.Name(item.Families[index]),value,maximum)).ToList();
            if (item.ReferenceValue.HasValue)
                bars.Insert(0,new MeasureRow(item.ReferenceLabel,item.ReferenceValue.Value,maximum,true));
            measures.ItemsSource = bars;
            var scale = Find<TextBlock>("AdvisorScale");
            scale.Visibility = Visible(item.ScaleMaximum.HasValue);
            scale.Text = item.ScaleMaximum.HasValue ? "Шкала от 0 до " + maximum.ToString("0.####",Ru) : "";
        }

        string AdvisorCatalogGroup(SurfaceKind kind)
        {
            string group = (string)Find<ListBox>("AdvisorGroups").SelectedItem;
            return Array.IndexOf(Catalog.ForGroup(group),kind) >= 0 ? group : Catalog.All;
        }

        void UpdateAdvisorAction()
        {
            var family = Find<ComboBox>("AdvisorFamily").SelectedItem;
            if (!(family is KeyValuePair<SurfaceKind,string>)) return;
            string prompt = ByMorph ? "Выбрать для начала перехода" : "Выбрать для модели";
            if (AdvisorCatalogGroup(((KeyValuePair<SurfaceKind,string>)family).Key) == Catalog.All)
                prompt += " · откроется каталог «Все структуры»";
            Find<TextBlock>("AdvisorApplyLabel").Text = prompt;
        }

        void ApplyAdvisorFamily()
        {
            var family = Find<ComboBox>("AdvisorFamily").SelectedValue;
            if (!(family is SurfaceKind)) return;
            var next = (SurfaceKind)family;
            string group = AdvisorCatalogGroup(next);
            CloseAdvisor();
            if (inspectingRemoved) CloseRemovedInspector();
            if (inspectingPath) ClosePathInspector();
            if (inspectingPores) ClosePoreInspector();
            SelectCatalogFamily(next, group);
            Find<ScrollViewer>("ParameterScroll").ScrollToTop();
            Find<ComboBox>("SurfaceChoices").Focus();
        }
    }
}
