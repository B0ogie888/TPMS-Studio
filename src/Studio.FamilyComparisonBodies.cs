using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        int pairBodySide = -1;
        CancellationTokenSource pairBodyHighlightWork, pairBodyEditWork;
        enum BodyAction { Keep, Toggle, Largest, Restore }

        sealed class PairBodyRow
        {
            internal FamilyComparisonBody Body { get; private set; }
            public int Id { get { return Body.Id; } }
            public string Volume { get { return BodyNumber(Body.VolumeMm3); } }
            public string Share { get { return BodyShare(Body.SharePercent, "0.####"); } }
            public bool Kept { get; private set; }
            public string State { get { return Kept ? "В модели" : "Исключено"; } }

            internal PairBodyRow(FamilyComparisonBody body,bool kept) { Body = body; Kept = kept; }
            public override string ToString() { return String.Format(Ru,"Тело {0}, {1} мм³, {2} %, {3}",Id,Volume,Share,State); }
        }

        static string BodyNumber(double value)
        {
            if (value >= .001) return value.ToString("0.####",Ru);
            return value.ToString(value >= .0000001 ? "0.########" : "G4",Ru);
        }

        static string BodyShare(double percent, string format)
        {
            if (percent > 99.995 && percent < 100)
                return percent > 99.99999999 ? ">99,99999999" : percent.ToString("0.########",Ru);
            return percent < .01 ? BodyNumber(percent) : percent.ToString(format,Ru);
        }

        void SetupPairBodies()
        {
            Find<Button>("PairBodiesA").Click += delegate { OpenPairBodies(0); };
            Find<Button>("PairBodiesB").Click += delegate { OpenPairBodies(1); };
            Find<Button>("PairBodyClose").Click += delegate { ClosePairBodies(); };
            Find<ListBox>("PairBodyList").SelectionChanged += async delegate { await HighlightPairBody(); };
            Find<Button>("PairBodyKeep").Click += async delegate { await EditPairBodies(BodyAction.Keep); };
            Find<Button>("PairBodyDelete").Click += async delegate { await EditPairBodies(BodyAction.Toggle); };
            Find<Button>("PairBodyLargest").Click += async delegate { await EditPairBodies(BodyAction.Largest); };
            Find<Button>("PairBodyRestore").Click += async delegate { await EditPairBodies(BodyAction.Restore); };
        }

        FamilyComparisonSample InspectedPairSample()
        {
            if (pairBodySide < 0 || pairResult == null) return null;
            return pairBodySide == 0 ? pairResult.First : pairResult.Second;
        }

        void OpenPairBodies(int index)
        {
            if (pairResult == null || pairBodyEditWork != null) return;
            if (pairBodySide == index) { ClosePairBodies(); return; }
            if (pairBodySide >= 0) ClosePairBodies();
            Find<Expander>("PairPorePanel").IsExpanded = false;
            pairBodySide = index;
            Find<Button>(index == 0 ? "PairBodiesA" : "PairBodiesB").Content = "Скрыть тела";
            var sample = InspectedPairSample();
            Find<TextBlock>("PairBodyTitle").Text = "Связные тела · " + Catalog.Name(sample.Kind);
            var panel = Find<Border>("PairBodyPanel");
            panel.Visibility = Visibility.Visible;
            ListPairBodies(sample, sample.Bodies.First(b => sample.IsBodyKept(b.Id)).Id);
            panel.BringIntoView();
        }

        void ListPairBodies(FamilyComparisonSample sample,int selectedId)
        {
            var rows = sample.Bodies.Select(b => new PairBodyRow(b,sample.IsBodyKept(b.Id))).ToArray();
            var list = Find<ListBox>("PairBodyList");
            list.ItemsSource = rows;
            list.SelectedItem = rows.First(row => row.Id == selectedId);
            list.ScrollIntoView(list.SelectedItem);
        }

        void ClosePairBodies()
        {
            if (pairBodySide < 0) return;
            int side = pairBodySide;
            pairBodySide = -1;
            Find<Button>(side == 0 ? "PairBodiesA" : "PairBodiesB").Content = "Показать тела";
            CancelPairBodyWork(ref pairBodyEditWork);
            CancelPairBodyWork(ref pairBodyHighlightWork);
            pairPreviews[side].ShowComparisonBody(null);
            Find<ListBox>("PairBodyList").ItemsSource = null;
            Find<Border>("PairBodyPanel").Visibility = Visibility.Collapsed;
            RefreshBodyActions();
        }

        static void CancelPairBodyWork(ref CancellationTokenSource current)
        {
            var previous = current;
            current = null;
            if (previous != null) previous.Cancel();
        }

        void RefreshBodyActions()
        {
            bool ready = pairBodyEditWork == null;
            foreach (string name in new[] {"PairBodiesA","PairBodiesB","PairExportA","PairExportB"})
                Find<Button>(name).IsEnabled = ready;
            Find<Expander>("PairPorePanel").IsEnabled = ready;
            var sample = InspectedPairSample();
            if (sample == null) return;
            var list = Find<ListBox>("PairBodyList");
            list.IsEnabled = ready;
            var row = list.SelectedItem as PairBodyRow;
            bool kept = row != null && row.Kept;
            Find<Button>("PairBodyKeep").IsEnabled = ready && kept && sample.BodyCount > 1;
            var toggle = Find<Button>("PairBodyDelete");
            toggle.Content = row == null || kept ? "Удалить выбранное" : "Вернуть выбранное";
            toggle.IsEnabled = ready && row != null && (!kept || sample.BodyCount > 1);
            toggle.ToolTip = kept && sample.BodyCount == 1 ? "В модели должно остаться хотя бы одно тело." : null;
            Find<Button>("PairBodyLargest").IsEnabled = ready && sample.BodyCount > 1;
            Find<Button>("PairBodyRestore").IsEnabled = ready && sample.BodyCount < sample.Bodies.Count;
            Find<TextBlock>("PairBodySummary").Text = ready
                ? String.Format(Ru,"В модели осталось {0} из {1}. Доли указаны от материала до удаления.{2}",
                    sample.BodyCount,sample.Bodies.Count,row != null && !kept ? " Выбранное тело исключено из экспорта." : "")
                : "Обновляем сетку и измерения…";
        }

        async Task HighlightPairBody()
        {
            CancelPairBodyWork(ref pairBodyHighlightWork);
            var sample = InspectedPairSample();
            if (sample == null) return;
            int side = pairBodySide;
            var row = Find<ListBox>("PairBodyList").SelectedItem as PairBodyRow;
            pairPreviews[side].ShowComparisonBody(null);
            RefreshBodyActions();
            if (row == null || pairBodyEditWork != null) return;
            var request = new CancellationTokenSource();
            pairBodyHighlightWork = request;
            var domain = pairResult.DomainSpec;
            try
            {
                var overlay = await Task.Run(() => Preview.PrepareComparisonBody(sample,row.Body,domain,request.Token),request.Token);
                if (pairBodyHighlightWork == request && !closed) pairPreviews[side].ShowComparisonBody(overlay);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (pairBodyHighlightWork == request && !closed) Find<TextBlock>("PairBodySummary").Text = e.Message;
            }
            finally
            {
                if (pairBodyHighlightWork == request) pairBodyHighlightWork = null;
                request.Dispose();
            }
        }

        async Task EditPairBodies(BodyAction action)
        {
            var sample = InspectedPairSample();
            var row = Find<ListBox>("PairBodyList").SelectedItem as PairBodyRow;
            if (sample == null || row == null || pairBodyEditWork != null) return;
            var kept = sample.Bodies.Where(b => sample.IsBodyKept(b.Id)).Select(b => b.Id).ToArray();
            int selectedId = row.Id;
            int[] nextIds;
            switch (action)
            {
                case BodyAction.Keep:
                    if (!row.Kept) return;
                    nextIds = new[]{row.Id};
                    break;
                case BodyAction.Largest: selectedId = kept[0]; nextIds = new[]{selectedId}; break;
                case BodyAction.Restore: nextIds = sample.Bodies.Select(b => b.Id).ToArray(); break;
                default:
                    nextIds = row.Kept ? kept.Where(id => id != row.Id).ToArray() : kept.Concat(new[]{row.Id}).ToArray();
                    if (row.Kept && nextIds.Length > 0) selectedId = nextIds[0];
                    break;
            }
            if (nextIds.Length == 0) return;
            var previous = pairResult;
            int side = pairBodySide;
            var request = new CancellationTokenSource();
            pairBodyEditWork = request;
            CancelPairBodyWork(ref pairBodyHighlightWork);
            RefreshBodyActions();
            try
            {
                var domain = previous.DomainSpec;
                Preview.Scene scene = null;
                var next = await Task.Run(() => {
                    var pair = previous.WithBodies(side == 0,nextIds,request.Token);
                    scene = Preview.PrepareMesh((side == 0 ? pair.First : pair.Second).Mesh,domain,null,request.Token);
                    return pair;
                },request.Token);
                if (closed || pairBodyEditWork != request || previous != pairResult) return;
                matchingPairViews = true;
                try { pairPreviews[side].ReplaceComparisonMesh(scene); }
                finally { matchingPairViews = false; }
                pairResult = next;
                Find<TextBlock>("PairSelectionNote").Visibility = Visible(
                    next.First.BodyCount < next.First.Bodies.Count || next.Second.BodyCount < next.Second.Bodies.Count);
                var edited = InspectedPairSample();
                SetPairMetrics(edited,side);
                RefreshPoresAfterBodyEdit(next);
                pairBodyEditWork = null;
                ListPairBodies(edited,selectedId);
                PairStatus("Состав обновлён. Экспорт сохранит оставшиеся тела. Проход через поры можно проверить снова.");
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (pairBodyEditWork == request && !closed) PairStatus(e.Message);
            }
            finally
            {
                if (pairBodyEditWork == request) pairBodyEditWork = null;
                if (!closed && pairBodySide == side) RefreshBodyActions();
                request.Dispose();
            }
        }
    }
}
