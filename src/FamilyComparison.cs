using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;

namespace TpmsStudio
{
    public sealed class FamilyComparisonBody
    {
        public int Id { get; private set; }
        public double VolumeMm3 { get; private set; }
        public double SharePercent { get; private set; }

        internal FamilyComparisonBody(int id, double volumeMm3, double originalMaterialMm3)
        {
            Id = id;
            VolumeMm3 = volumeMm3;
            SharePercent = 100 * (volumeMm3 / originalMaterialMm3);
        }
    }

    public sealed class FamilyComparisonSample
    {
        readonly FamilyComparisonSample original;
        readonly int[] bodyByFace;
        readonly bool[] kept;
        public SurfaceKind Kind { get; private set; }
        public MeshData Mesh { get; private set; }
        public double ThicknessMm { get; private set; }
        public double MaterialMm3 { get; private set; }
        public double PorosityPercent { get; private set; }
        public int BodyCount { get; private set; }
        public ReadOnlyCollection<FamilyComparisonBody> Bodies { get; private set; }
        public SingleBodyFitReport SingleBody { get; private set; }

        internal FamilyComparisonSample(SurfaceKind kind, PorosityResult built, CancellationToken token)
        {
            Kind = kind;
            Mesh = built.Mesh;
            ThicknessMm = built.ThicknessMm;
            MaterialMm3 = built.MaterialCm3 * 1000;
            PorosityPercent = built.Percent;
            SingleBody = built.SingleBody;
            double[] volumes;
            if (SingleBody != null) volumes = new[] {MaterialMm3};
            else bodyByFace = MorphBodies.RankMaterialBodies(Mesh,token,out volumes);
            double total = 0;
            foreach (double volume in volumes) total += volume;
            var bodies = new FamilyComparisonBody[volumes.Length];
            for (int i=0; i<bodies.Length; i++)
                bodies[i] = new FamilyComparisonBody(i+1,volumes[i],total);
            Bodies = Array.AsReadOnly(bodies);
            BodyCount = bodies.Length;
        }

        FamilyComparisonSample(FamilyComparisonSample source, bool[] keep, int count, double domainMm3, CancellationToken token)
        {
            original = source;
            kept = keep;
            Kind = source.Kind;
            ThicknessMm = source.ThicknessMm;
            Bodies = source.Bodies;
            BodyCount = count;
            Mesh = MorphBodies.CopyFaces(source.Mesh,source.bodyByFace,id => keep[id],token);
            MaterialMm3 = Porosity.MeshVolumeMm3(Mesh,token);
            PorosityPercent = Porosity.VoidPercent(MaterialMm3,domainMm3);
        }

        void ValidateId(int id)
        {
            if (id < 1 || id > Bodies.Count) throw new ArgumentOutOfRangeException("id","Такого тела нет в этой модели.");
        }

        public bool IsBodyKept(int id)
        {
            ValidateId(id);
            return kept == null || kept[id];
        }

        public MeshData GetBodyMesh(int id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ValidateId(id);
            if (BodyCount == 1 && IsBodyKept(id)) return Mesh;
            var source = original ?? this;
            return MorphBodies.CopyFaces(source.Mesh,source.bodyByFace,label => label == id,token);
        }

        internal FamilyComparisonSample WithBodies(IEnumerable<int> ids, double domainMm3, CancellationToken token)
        {
            if (ids == null) throw new ArgumentNullException("keepIds");
            token.ThrowIfCancellationRequested();
            var keep = new bool[Bodies.Count+1];
            int count = 0;
            bool subset = true;
            foreach (int id in ids)
            {
                token.ThrowIfCancellationRequested();
                ValidateId(id);
                if (keep[id]) continue;
                keep[id] = true;
                if (kept != null && !kept[id]) subset = false;
                count++;
            }
            if (count == 0) throw new ArgumentException("Оставьте хотя бы одно тело в модели.","keepIds");
            var source = original ?? this;
            if (count == Bodies.Count) return source;
            if (count == BodyCount && subset) return this;
            return new FamilyComparisonSample(source,keep,count,domainMm3,token);
        }
    }

    public sealed class FamilyComparisonResult
    {
        readonly Spec domainSpec;
        internal Spec DomainSpec { get { return domainSpec.WithThickness(domainSpec.Thickness); } }
        internal Plate DomainHost { get; private set; }
        public FamilyComparisonSample First { get; private set; }
        public FamilyComparisonSample Second { get; private set; }
        public double TargetPercent { get; private set; }

        public FamilyComparisonResult WithBodies(bool first, IEnumerable<int> keepIds, CancellationToken token)
        {
            var before = first ? First : Second;
            var after = before.WithBodies(keepIds,Porosity.RegionVolumeMm3(domainSpec,DomainHost),token);
            token.ThrowIfCancellationRequested();
            if (after == before) return this;
            return new FamilyComparisonResult(first ? after : First,first ? Second : after,TargetPercent,domainSpec,DomainHost);
        }

        internal FamilyComparisonResult(FamilyComparisonSample first, FamilyComparisonSample second, double targetPercent,
            Spec domainSpec, Plate domainHost)
        {
            First = first;
            Second = second;
            TargetPercent = targetPercent;
            this.domainSpec = domainSpec.WithThickness(domainSpec.Thickness);
            DomainHost = domainHost;
        }
    }

    public static class FamilyComparison
    {
        public static FamilyComparisonResult Build(Spec template, Plate host, SurfaceKind first, SurfaceKind second,
            double targetPercent, CancellationToken token, Action<SurfaceKind> startingFamily = null)
        {
            return Build(template,host,first,second,targetPercent,token,startingFamily,false);
        }

        public static FamilyComparisonResult Build(Spec template, Plate host, SurfaceKind first, SurfaceKind second,
            double targetPercent, CancellationToken token, Action<SurfaceKind> startingFamily, bool singleBody)
        {
            if (template == null) throw new ArgumentNullException("template");
            token.ThrowIfCancellationRequested();
            if (first == second) throw new ArgumentException("Для сравнения выберите два разных семейства.");
            if (!Enum.IsDefined(typeof(SurfaceKind), first) || !Enum.IsDefined(typeof(SurfaceKind), second))
                throw new ArgumentException("Выберите семейства из каталога.");
            Porosity.ValidateTarget(targetPercent);

            // Both fits use one snapshot of the domain, period, grid and refinement settings.
            var spec = template.WithThickness(template.Thickness);
            var a = BuildSample(spec, host, first, targetPercent, token, startingFamily, singleBody);
            var b = BuildSample(spec, host, second, targetPercent, token, startingFamily, singleBody);
            token.ThrowIfCancellationRequested();
            return new FamilyComparisonResult(a, b, targetPercent, spec, host);
        }

        static FamilyComparisonSample BuildSample(Spec spec, Plate host, SurfaceKind kind,
            double targetPercent, CancellationToken token, Action<SurfaceKind> startingFamily, bool singleBody)
        {
            token.ThrowIfCancellationRequested();
            var sampleSpec = spec.WithThickness(spec.Thickness);
            sampleSpec.Kind = kind;
            if (startingFamily != null) startingFamily(kind);
            try
            {
                var built = singleBody ? Porosity.BuildSingleBody(sampleSpec, host, targetPercent, token) :
                                         Porosity.Build(sampleSpec, host, targetPercent, token);
                return new FamilyComparisonSample(kind, built, token);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException(Catalog.Name(kind) + ". " + ex.Message, ex);
            }
        }
    }
}
