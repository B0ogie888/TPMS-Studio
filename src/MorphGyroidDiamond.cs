using System;
using System.Globalization;
using System.Threading;

namespace TpmsStudio
{
    public static class MorphGyroidDiamond
    {
        public const double TolerancePercent = MorphStructures.TolerancePercent;
        public const double WindowTolerancePercent = MorphStructures.WindowTolerancePercent;

        public static MorphResult Build(Spec spec, Plate plate, MorphProfile profile, CancellationToken token)
        {
            return MorphStructures.Build(spec, plate, profile, token);
        }
    }

    public static class MorphStructures
    {
        public const double TolerancePercent = 1.0;
        public const double WindowTolerancePercent = 2.0;
        const int Count = 5;

        public static MorphResult Build(Spec spec, Plate plate, MorphProfile profile, CancellationToken token)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            if (profile == null) throw new ArgumentNullException("profile");
            token.ThrowIfCancellationRequested();
            spec = spec.WithThickness(Geometry.MinimumWallMm);
            profile = profile.Snapshot();
            if (profile.BridgeBand) profile.ConnectedOnly = true;
            Geometry.Validate(spec);
            profile.Validate(spec);
            profile.ValidateResolution(spec, plate);
            return new Fit(spec, plate, profile, token).Run();
        }

        sealed class Trial
        {
            internal MeshData Mesh;
            internal double[] Material, Percent;
            internal bool Exportable;
            internal MorphBodies Bodies;
        }

        sealed class RegistrationException : ArgumentException
        {
            internal RegistrationException(string message) : base(message) { }
        }

        sealed class Fit
        {
            readonly Spec spec;
            readonly Plate plate;
            readonly MorphProfile profile;
            readonly CancellationToken token;
            readonly GradedVolumes volumes;
            readonly double minimum, maximum, left, right;
            readonly double[] walls = new double[Count];
            readonly double plus, minus, plusPosition, minusPosition;
            int sign;
            bool calibrateRetainedBody;

            double SampledGradient { get { return sign == 1 ? plus : minus; } }
            double GradientPosition { get { return sign == 1 ? plusPosition : minusPosition; } }

            static bool Resolved(double gradient) { return gradient >= .10 && !double.IsInfinity(gradient); }

            internal Fit(Spec spec, Plate plate, MorphProfile profile, CancellationToken token)
            {
                this.spec = spec; this.plate = plate; this.profile = profile; this.token = token;
                double lo = GradedProfile.Coordinate(new V3(spec.XMin,spec.YMin,spec.ZMin),profile.Axis);
                double hi = GradedProfile.Coordinate(new V3(spec.XMax,spec.YMax,spec.ZMax),profile.Axis);
                left = profile.Center - profile.Width/2;
                right = profile.Center + profile.Width/2;
                double cut1 = left + profile.Width/3, cut2 = right - profile.Width/3;
                volumes = new GradedVolumes(spec,plate,profile.Axis,
                    new[]{lo,left,left,cut1,cut1,cut2,cut2,right,right,hi},token,
                    new[]{"плато " + profile.FromKind,"первая треть перехода","средняя треть перехода","последняя треть перехода","плато " + profile.ToKind},
                    profile.UsesLegacyBlend ? double.NaN : left,right);
                minimum = Geometry.MinimumWallMm;
                maximum = spec.Period * Geometry.MaximumWallFraction;
                SetInitialWalls();
                plus = new MorphField(spec,profile,1,walls).SampleGradient(spec,token,out plusPosition);
                minus = new MorphField(spec,profile,-1,walls).SampleGradient(spec,token,out minusPosition);
                if (double.IsInfinity(plus) && double.IsInfinity(minus))
                    throw new ArgumentException("Не удалось разрешить среднюю поверхность в полосе. Измените центр или ширину перехода.");
                sign = double.IsInfinity(minus) || (!double.IsInfinity(plus) && plus >= minus - 1e-7) ? 1 : -1;
                if (!Resolved(SampledGradient))
                    throw new ArgumentException(String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                        "Слабый градиент средней поверхности в переходе около {0} = {1:G6} мм (поперечная периодическая ячейка). Измените центр или ширину перехода.",profile.Axis,GradientPosition));
            }

            void SetInitialWalls()
            {
                // Preserve the established Gyroid -> Diamond fit, including its first trial.
                if (profile.UsesLegacyBlend)
                {
                    double solidFraction = 1-profile.TargetPercent/100;
                    for (int i = 0; i < Count; i++)
                        walls[i] = Bound(spec.Period*solidFraction/(3.1+.2*i));
                    return;
                }
                var endSpec = spec.WithThickness(minimum);
                endSpec.Kind = profile.ToKind;
                double first = new GradedCalibration(spec,token).Wall(profile.TargetPercent);
                double last = new GradedCalibration(endSpec,token).Wall(profile.TargetPercent);
                for (int i = 0; i < Count; i++)
                    walls[i] = first + (last-first)*i/(Count-1);
            }

            double Bound(double wall) { return Math.Max(minimum, Math.Min(maximum, wall)); }

            Trial Evaluate(double[] trialWalls,bool rememberPartition = false)
            {
                token.ThrowIfCancellationRequested();
                bool exportable;
                var field = new MorphField(spec,profile,sign,trialWalls);
                var mesh = Geometry.BuildCore(spec.WithThickness(trialWalls[0]),plate,token,true,out exportable,null,field);
                if (calibrateRetainedBody && exportable)
                {
                    bool pending = mesh.PendingSolidCheck;
                    if (SolidMeshPrecision.TryWeld(ref mesh,token))
                    {
                        mesh.PendingSolidCheck = pending;
                        var selection = MorphBodies.Analyze(mesh,profile.Axis,left,right,true,token,rememberPartition);
                        var trial = Measure(selection.Mesh,selection.Bridges != 0);
                        trial.Bodies = selection;
                        return trial;
                    }
                    exportable = false;
                }
                return Measure(mesh,exportable);
            }

            Trial Measure(MeshData mesh, bool exportable)
            {
                double[] material = volumes.Measure(mesh,token), percent = new double[material.Length];
                for (int i = 0; i < percent.Length; i++)
                    percent[i] = volumes.Region[i] > 0 ? 100*(1-material[i]/volumes.Region[i]) : double.NaN;
                return new Trial { Mesh=mesh, Exportable=exportable, Percent=percent, Material=material };
            }

            bool BandWindow(int i)
            {
                double u = volumes.Positions[i-Count];
                return u >= left && u <= right && volumes.Region[i] > 0;
            }

            double BandPercent(Trial trial)
            {
                double material = 0, total = 0;
                for (int i = 1; i <= 3; i++) { material += trial.Material[i]; total += volumes.Region[i]; }
                return 100*(1-material/total);
            }

            double WindowError(Trial trial)
            {
                double maximumError = double.NaN;
                for (int i = Count; i < trial.Percent.Length; i++)
                    if (BandWindow(i))
                    {
                        double error = Math.Abs(trial.Percent[i] - profile.TargetPercent);
                        if (double.IsNaN(maximumError) || error > maximumError) maximumError = error;
                    }
                return maximumError;
            }

            bool Reached(Trial trial)
            {
                if (Math.Abs(trial.Percent[0]-profile.TargetPercent) > TolerancePercent ||
                    Math.Abs(trial.Percent[4]-profile.TargetPercent) > TolerancePercent ||
                    Math.Abs(BandPercent(trial)-profile.TargetPercent) > TolerancePercent) return false;
                for (int i = 1; i <= 3; i++)
                    if (Math.Abs(trial.Percent[i]-profile.TargetPercent) > 3) return false;
                double error = WindowError(trial);
                return double.IsNaN(error) || error <= WindowTolerancePercent;
            }

            internal MorphResult Run()
            {
                // Both signs represent the same pure destination sheet. On a clipped host the
                // better-conditioned registration can still sever the material or miss its target.
                var initialWalls = (double[])walls.Clone();
                try { return FitRegistration(); }
                catch (RegistrationException first)
                {
                    if (!Resolved(sign == 1 ? minus : plus)) throw;
                    sign = -sign;
                    Array.Copy(initialWalls,walls,Count);
                    try { return FitRegistration(); }
                    catch (RegistrationException second)
                    {
                        if (first.Message == second.Message) throw;
                        throw new ArgumentException("Первая ориентация поля. " + first.Message +
                            " Противоположная ориентация. " + second.Message);
                    }
                }
            }

            MorphResult FitRegistration()
            {
                calibrateRetainedBody = false;
                Trial current = Evaluate(walls,true);
                bool missingRetainedBridge = false;
                for (int iteration = 0; iteration < 9; iteration++)
                {
                    bool reached = Reached(current);
                    if (reached && current.Exportable && Geometry.PrepareSolidOutput(current.Mesh,token))
                    {
                        var beforeRepair = current.Bodies;
                        current = Measure(current.Mesh,true);
                        current.Bodies = beforeRepair;
                        reached = Reached(current);
                    }
                    if (reached && current.Exportable)
                    {
                        var welded = current.Mesh;
                        if (SolidMeshPrecision.TryWeld(ref welded,token))
                        {
                            var final = MorphBodies.Analyze(welded,profile.Axis,left,right,profile.ConnectedOnly,token,true);
                            if (final.Bridges == 0)
                                throw new RegistrationException("В построенном STL поверхность материала не соединяет два края переходной полосы. Измените положение перехода, ширину, цель или детализацию.");
                            final.IncludeEarlierSelection(current.Bodies);
                            if (profile.ConnectedOnly && final.After != 1)
                                throw new RegistrationException("Не удалось выделить одно тело, соединяющее края перехода.");
                            current.Mesh = final.Mesh;
                            if (profile.ConnectedOnly) current = Measure(final.Mesh,true);
                            current.Bodies = final;
                            if (Reached(current)) return profile.BridgeBand ? CompleteWithBridges(current) : Complete(current);
                            // Removing islands changed the achieved porosity. All subsequent
                            // finite-difference probes must measure the same physical body.
                            calibrateRetainedBody = true;
                            reached = false;
                        }
                    }
                    missingRetainedBridge = calibrateRetainedBody && current.Bodies != null && current.Bodies.Bridges == 0;
                    if (iteration == 8) break;
                    // Rejected candidates contribute measurements only. The next
                    // five derivative builds do not use their mesh or island partition.
                    current.Mesh = null;
                    current.Bodies = null;
                    if (reached)
                    {
                        // Move slightly off quantized coincidences while keeping the requested density.
                        for (int i = 0; i < Count; i++)
                            walls[i] = Bound(walls[i] + Math.Sin((iteration+1)*(i+1))*spec.Period*.0002);
                    }
                    else
                    {
                        double[] step = Step(current);
                        double maxMove = 0;
                        for (int i = 0; i < Count; i++)
                        {
                            double next = Bound(walls[i] + step[i]);
                            maxMove = Math.Max(maxMove,Math.Abs(next-walls[i]));
                            walls[i] = next;
                        }
                        if (maxMove < spec.Period*1e-7) break;
                    }
                    current = Evaluate(walls,true);
                }
                if (missingRetainedBridge)
                    throw new RegistrationException("При подборе толщины не удалось сохранить одно тело, проходящее в оба плато. Измените центр, ширину перехода или целевую пористость.");
                string window = "";
                double error = WindowError(current);
                if (error > WindowTolerancePercent)
                    for (int i = Count; i < current.Percent.Length; i++)
                        if (BandWindow(i) && Math.Abs(current.Percent[i]-profile.TargetPercent) == error)
                        {
                            window = String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                                " Окно с центром {0} = {1:G6} мм дало {2:F2} %.",profile.Axis,volumes.Positions[i-Count],current.Percent[i]);
                            break;
                        }
                throw new RegistrationException(String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                    "Цель {0:G5} % не достигнута для экспортируемого перехода. Плато {1:F2} и {2:F2} %, полоса {3:F2} %.{4} Измените цель, центр, ширину или детализацию.",
                    profile.TargetPercent,current.Percent[0],current.Percent[4],BandPercent(current),window));
            }

            // Fit in measured percentage points. Finite differences use the same clipped
            // tetrahedra and the same STL precision as the result, including an imported body's holes.
            double[] Step(Trial current)
            {
                int rows = current.Percent.Length;
                var derivative = new double[rows,Count];
                for (int col = 0; col < Count; col++)
                {
                    var probe = (double[])walls.Clone();
                    double change = spec.Period*.008;
                    if (probe[col] + change > maximum) change = -change;
                    probe[col] = Bound(probe[col]+change);
                    change = probe[col]-walls[col];
                    if (change == 0) continue;
                    var next = Evaluate(probe);
                    if (calibrateRetainedBody && !next.Exportable) continue;
                    for (int row = 0; row < rows; row++)
                        derivative[row,col] = (next.Percent[row]-current.Percent[row])/change;
                }
                var normal = new double[Count,Count+1];
                // Penalize the error beyond the acceptable ripple of individual windows.
                for (int row = 0; row < rows; row++)
                {
                    if (row >= Count && !BandWindow(row)) continue;
                    double residual = profile.TargetPercent-current.Percent[row];
                    double weight = row == 0 || row == 4 ? 4 : 1;
                    if (row >= Count)
                    {
                        if (Math.Abs(residual) < .8) continue;
                        residual -= Math.Sign(residual)*.8;
                        // The finer profile has eight times as many samples per period.
                        // Its aggregate influence stays comparable to the two plateaus.
                        weight = profile.UsesLegacyBlend ? 2 : .25;
                    }
                    for (int i = 0; i < Count; i++)
                    {
                        double first = weight*derivative[row,i];
                        for (int j = 0; j < Count; j++) normal[i,j] += first*derivative[row,j];
                        normal[i,Count] += first*residual;
                    }
                }
                double diagonal = 0;
                for (int i = 0; i < Count; i++) diagonal = Math.Max(diagonal,normal[i,i]);
                for (int i = 0; i < Count; i++) normal[i,i] += Math.Max(1e-8,diagonal*.0005);
                var step = Solve(normal);
                double limit = spec.Period*.12;
                for (int i = 0; i < Count; i++) step[i] = Math.Max(-limit,Math.Min(limit,step[i]));
                return step;
            }

            static double[] Solve(double[,] a)
            {
                for (int i = 0; i < Count; i++)
                {
                    int pivot = i;
                    for (int j = i+1; j < Count; j++)
                        if (Math.Abs(a[j,i]) > Math.Abs(a[pivot,i])) pivot = j;
                    for (int j = i; j <= Count; j++)
                    {
                        double t = a[i,j]; a[i,j] = a[pivot,j]; a[pivot,j] = t;
                    }
                    double diagonal = a[i,i];
                    for (int j = i; j <= Count; j++) a[i,j] /= diagonal;
                    for (int m = 0; m < Count; m++)
                    {
                        if (m == i) continue;
                        double multiplier = a[m,i];
                        for (int j = i; j <= Count; j++) a[m,j] -= multiplier*a[i,j];
                    }
                }
                var result = new double[Count];
                for (int i = 0; i < Count; i++) result[i] = a[i,Count];
                return result;
            }

            MorphResult CompleteWithBridges(Trial baseline)
            {
                // Fit the same walls and retain the same branches as the unbridged
                // project first. Only additions are allowed after this point.
                int before, count;
                var mesh = MorphBandBridge.Connect(baseline.Mesh, spec, plate, profile.Axis, left, right,
                                                   token, out count, out before);
                var measured = count == 0 ? baseline : Measure(mesh, true);
                measured.Bodies = baseline.Bodies;
                if (!Reached(measured))
                    throw new ArgumentException(String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                        "После добавления перемычек пористость вышла за допуск. На плато {0:F2} и {1:F2} %, в полосе {2:F2} %. Измените ширину перехода или целевую пористость.",
                        measured.Percent[0], measured.Percent[4], BandPercent(measured)));
                var result = Complete(measured);
                if (count != 0)
                {
                    var final = MorphBodies.Analyze(mesh,profile.Axis,left,right,false,token,false);
                    if (final.Before != 1 || final.Bridges == 0)
                        throw new ArgumentException("После добавления перемычек вся модель должна оставаться одним сквозным телом.");
                    result.BoundaryComponents = final.Boundaries;
                    result.BridgingComponents = final.Bridges;
                    result.BandAddedVolumeMm3 = Porosity.MeshVolumeMm3(mesh,token) - Porosity.MeshVolumeMm3(baseline.Mesh,token);
                    if (!(result.BandAddedVolumeMm3 > 0))
                        throw new ArgumentException("Не подтверждён положительный объём добавленных перемычек.");
                }
                result.BandBridgeCount = count;
                result.BandBodiesBefore = before;
                result.BandBodiesAfter = 1; // Connect returns only after checking the cut band.
                return result;
            }

            MorphResult Complete(Trial trial)
            {
                double volume = Porosity.MeshVolumeMm3(trial.Mesh,token);
                var removed = trial.Bodies.DescribeRemoved(token);
                double removedVolume = 0;
                foreach (var body in removed) removedVolume += body.VolumeMm3;
                var profileValues = new double[volumes.Positions.Length];
                Array.Copy(trial.Percent,Count,profileValues,0,profileValues.Length);
                return new MorphResult {
                    Mesh=trial.Mesh, MaterialCm3=volume/1000,
                    Percent=100*(1-volume/Porosity.RegionVolumeMm3(spec,plate)),
                    ThicknessMm=new[]{walls[0],walls[4]}, ControlThicknessMm=(double[])walls.Clone(),
                    PlateauPercent=new[]{trial.Percent[0],trial.Percent[4]},
                    PlateauVolumeMm3=new[]{volumes.Region[0],volumes.Region[4]},
                    PlateauMaterialMm3=new[]{trial.Material[0],trial.Material[4]},
                    TransitionPercent=BandPercent(trial), MaxTransitionWindowError=WindowError(trial),
                    ProfilePositionMm=volumes.Positions, ProfilePercent=profileValues,
                    ToFieldSign=sign, MinimumSampledGradient=SampledGradient, MinimumGradientPositionMm=GradientPosition,
                    TransitionThirdsPercent=new[]{trial.Percent[1],trial.Percent[2],trial.Percent[3]},
                    BoundaryComponents=trial.Bodies.Boundaries, BridgingComponents=trial.Bodies.Bridges,
                    MaterialBodiesBefore=trial.Bodies.Before, MaterialBodiesAfter=trial.Bodies.After,
                    RemovedVolumeMm3=removedVolume, RemovedBodies=removed
                };
            }
        }
    }
}
