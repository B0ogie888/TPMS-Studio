using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static void GuideKey(Studio ui, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(ui.Window), 0, key);
        args.RoutedEvent = Keyboard.PreviewKeyDownEvent;
        ui.Window.RaiseEvent(args);
        Require(args.Handled, "Guide shortcut not handled: " + key);
    }

    static async Task CheckAdvisor(string[] args)
    {
        string artifacts = args.Length > 3 ? args[3] : null;
        string project = Path.Combine(args[2],"advisor-example.tpms.json");
        var ui = new Studio(null);
        var window = ui.Window;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Width = 920;
        window.Height = 680;
        window.Show();
        try
        {
            var export = Control<Button>(ui,"ExportButton");
            var category = Control<ComboBox>(ui,"Category");
            var choice = Control<ComboBox>(ui,"SurfaceChoices");
            var groups = Control<ListBox>(ui,"AdvisorGroups");
            var cases = Control<ListBox>(ui,"AdvisorCases");
            var families = Control<ComboBox>(ui,"AdvisorFamily");
            var apply = Control<Button>(ui,"AdvisorApply");
            var title = Control<TextBlock>(ui,"AdvisorTitle");
            await Until(() => export.IsEnabled, "Initial model did not finish.");
            GuideKey(ui,Key.F1);
            await Dispatcher.Yield(DispatcherPriority.Render);
            Require(Control<Grid>(ui,"AdvisorPage").IsVisible && !window.AllowDrop &&
                    Equals(groups.SelectedItem,Catalog.Mechanics), "F1 did not open comparison.");
            int count = 0;
            foreach (string group in StructureAdvisor.Groups)
            {
                groups.SelectedItem = group;
                var rows = StructureAdvisor.ForGroup(group);
                Require(cases.Items.Count == rows.Length && rows.Length > 0,"Missing rows for " + group);
                for (int i = 0; i < rows.Length; i++)
                {
                    cases.SelectedIndex = i;
                    await Dispatcher.Yield(DispatcherPriority.DataBind);
                    var item = rows[i];
                    Require(title.Text == item.Task && families.Items.Count == item.Families.Length,
                            "Wrong case or family list for " + item.Task);
                    Require(Equals(Control<Button>(ui,"AdvisorSource").ToolTip,item.SourceUrl),
                            "Wrong source for " + item.Task);
                    var bars = Control<ItemsControl>(ui,"AdvisorMeasures");
                    Require(Control<Border>(ui,"AdvisorChart").IsVisible == (item.Values.Length > 0)
                            && bars.Items.Count == item.Values.Length + (item.ReferenceValue.HasValue ? 1 : 0),
                            "Quantitative results did not follow selection.");
                    if (item.ReferenceValue.HasValue)
                    {
                        var control = bars.Items[0];
                        var type = control.GetType();
                        double value = item.ReferenceValue.Value;
                        Require(Equals(type.GetProperty("Name").GetValue(control),item.ReferenceLabel) &&
                                Equals(type.GetProperty("Amount").GetValue(control),value.ToString("0.####",System.Globalization.CultureInfo.GetCultureInfo("ru-RU"))) &&
                                Equals(type.GetProperty("IsReference").GetValue(control),true), "Reference panel label/value missing.");
                        double filled = ((GridLength)type.GetProperty("Filled").GetValue(control)).Value;
                        double rest = ((GridLength)type.GetProperty("Remaining").GetValue(control)).Value;
                        Require(Math.Abs(filled - value) < 1e-10 && Math.Abs(filled + rest - item.ScaleMaximum.Value) < 1e-10 &&
                                Control<TextBlock>(ui,"AdvisorScale").IsVisible, "Reference used an incorrect scale.");
                        Require(families.Items.Count == item.Values.Length, "The experimental control is selectable as a TPMS family.");
                    }
                    count++;
                }
            }
            window.UpdateLayout();
            var footer = apply.TranslatePoint(new Point(apply.ActualWidth,apply.ActualHeight), window);
            Require(footer.X < window.ActualWidth && footer.Y < window.ActualHeight && apply.ActualWidth > 80,
                    "Family action clipped at 920 by 680.");
            Snapshot(ui,artifacts,"structure-help-compact");
            families.IsDropDownOpen = true;
            GuideKey(ui,Key.Escape);
            Require(!families.IsDropDownOpen && Control<Grid>(ui,"AdvisorPage").IsVisible, "Esc skipped the open family list.");
            GuideKey(ui,Key.Escape);
            Require(export.IsVisible && export.IsEnabled && window.AllowDrop && !Field<bool>(ui,"projectChanged"),
                    "Browsing changed the project or invalidated the model.");

            Control<Expander>(ui,"FamilyGuide").IsExpanded = true;
            await Dispatcher.Yield(DispatcherPriority.Render);
            Click(ui,"CatalogAdvisor");
            groups.SelectedItem = Catalog.Mechanics;
            cases.SelectedIndex = 0;
            window.Width = 1240;
            window.Height = 858;
            await Dispatcher.Yield(DispatcherPriority.Render);
            ((ListBoxItem)cases.ItemContainerGenerator.ContainerFromIndex(0)).Focus();
            Snapshot(ui,artifacts,"structure-help");
            Click(ui,"AdvisorBack");
            File.Copy(Path.Combine(Path.GetDirectoryName(args[0]),"gyroid-diamond.tpms.json"),project);
            var load = typeof(Studio).GetMethod("LoadFileAsync",Private);
            Require(await (Task<bool>)load.Invoke(ui,new object[] {project,null}),"Could not open morph project.");
            string period = Control<TextBox>(ui,"Period").Text;
            Click(ui,"OpenAdvisor");
            groups.SelectedItem = Catalog.Mechanics;
            cases.SelectedIndex = 0;
            families.SelectedValue = SurfaceKind.Diamond;
            Require(Control<TextBlock>(ui,"AdvisorApplyLabel").Text.Contains("начала перехода"),
                    "The guide did not say which morph endpoint will change.");
            Click(ui,"AdvisorApply");
            Require(Equals(category.SelectedItem,Catalog.Mechanics) && Equals(choice.SelectedValue,SurfaceKind.Diamond)
                    && Equals(Control<ComboBox>(ui,"MorphTo").SelectedValue,SurfaceKind.Gyroid)
                    && !export.IsEnabled, "Applying a family broke morph direction, category, or export state.");
            Click(ui,"SaveButton");
            Require(await (Task<bool>)load.Invoke(ui,new object[] {project,null}),"Could not reopen saved selection.");
            Require(Equals(category.SelectedItem,Catalog.Mechanics) && Control<RadioButton>(ui,"MorphMode").IsChecked == true &&
                    Equals(choice.SelectedValue,SurfaceKind.Diamond) && Equals(Control<ComboBox>(ui,"MorphTo").SelectedValue,SurfaceKind.Gyroid)
                    && Control<TextBox>(ui,"Period").Text == period, "Project did not preserve guide selection and geometry settings.");

            Click(ui,"OpenAdvisor");
            families.SelectedValue = SurfaceKind.Gyroid;
            bool outside = !Catalog.ForGroup(Catalog.Mechanics).Contains(SurfaceKind.Gyroid);
            if (outside)
                Require(Control<TextBlock>(ui,"AdvisorApplyLabel").Text.Contains(Catalog.All), "Missing filter change notice.");
            Click(ui,"AdvisorApply");
            Require(Equals(category.SelectedItem,outside ? Catalog.All : Catalog.Mechanics)
                    && Equals(choice.SelectedValue,SurfaceKind.Gyroid), "Comparison control family not selected.");
            await CheckNewFamilyFromAdvisor(ui,args,artifacts);
            Console.WriteLine("{0} comparison cases passed. Compact layout, catalog and F1/Esc entry, chart/source changes, browse without edits, saved morph swap and reference family application passed.",count);
        }
        finally { window.Hide(); File.Delete(project); }
    }

    static async Task CheckNewFamilyFromAdvisor(Studio ui, string[] args, string artifacts)
    {
        string example = Path.Combine(Path.GetDirectoryName(args[0]),"lidinoid.tpms.json");
        string project = Path.Combine(args[2],"Образец для сжатия.tpms.json");
        string stl = Path.Combine(args[2],"advisor-i2y.stl");
        var load = typeof(Studio).GetMethod("LoadFileAsync",Private);
        var export = Control<Button>(ui,"ExportButton");
        try
        {
            File.Copy(example,project);
            Require(await (Task<bool>)load.Invoke(ui,new object[] {project,null}),"Could not load the 70% sample.");
            Control<Expander>(ui,"FamilyGuide").IsExpanded = false;
            Click(ui,"OpenAdvisor");
            Control<ListBox>(ui,"AdvisorGroups").SelectedItem = Catalog.Mechanics;
            var rows = StructureAdvisor.ForGroup(Catalog.Mechanics);
            var cases = Control<ListBox>(ui,"AdvisorCases");
            cases.SelectedIndex = Array.FindIndex(rows,item => item.Families.Contains(SurfaceKind.I2Y));
            var family = Control<ComboBox>(ui,"AdvisorFamily");
            family.SelectedValue = SurfaceKind.I2Y;
            Require(Equals(family.SelectedValue,SurfaceKind.I2Y),"I2-Y is missing from the comparison.");
            Click(ui,"AdvisorApply");
            Require(!export.IsEnabled && Equals(Control<ComboBox>(ui,"SurfaceChoices").SelectedValue,SurfaceKind.I2Y),
                    "Choosing I2-Y failed to invalidate the old result.");
            Click(ui,"BuildButton");
            await Until(() => export.IsEnabled,"I2-Y could not be built from the guide.");
            var first = ExportDigest(ui,stl);
            var body = await Task.Run(() => Plate.ReadStl(stl));
            var porosity = 100 * (1 - body.VolumeMm3 / (16 * 16 * 8));
            Require(Math.Abs(porosity - 70) <= 0.1,"Unexpected porosity in the exported I2-Y sample.");
            Click(ui,"SaveButton");
            Require(await (Task<bool>)load.Invoke(ui,new object[] {project,null}),"Saved I2-Y family did not reopen.");
            Require(Equals(Control<ComboBox>(ui,"SurfaceChoices").SelectedValue,SurfaceKind.I2Y) &&
                    Equals(Control<ComboBox>(ui,"Category").SelectedItem,Catalog.Mechanics), "I2-Y family/group did not survive saving.");
            Click(ui,"BuildButton");
            await Until(() => export.IsEnabled,"Reopened I2-Y model could not be built.");
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"structure-editor");
            Require(ExportDigest(ui,stl) == first,"Saved guide selection changed the I2-Y geometry.");
            Console.WriteLine("I2-Y built from the guide, saved and reopened. Byte-identical STL, exported porosity {0:F4}%.",porosity);
        }
        finally { File.Delete(project); File.Delete(stl); }
    }
}
