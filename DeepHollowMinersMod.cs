using OFS.Sdk;

namespace OFS.DeepHollow.Miners;

public sealed class DeepHollowMinersMod : IOFSMod
{
    private const string SiteRootName = "OFS Deep Hollow Site";
    private static readonly UnityVector3 Staging = new(4000f, 50.2f, 3970f);

    private readonly List<MinerWorker> _workers = [];
    private IModContext? _context;
    private IMechanic? _mechanic;
    private bool _spawned;
    private float _retryDelay;

    public void Load(IModContext context)
    {
        _context = context;
        _mechanic = context.Mechanics.Register(new MechanicDefinition(
            "deep-hollow-physical-miners",
            Update));
        context.Log.Info("Deep Hollow Miners loaded; waiting for the mining site.");
    }

    public void Unload()
    {
        _mechanic?.Dispose();
        foreach (var worker in _workers) worker.Npc.Dispose();
        _workers.Clear();
        _context = null;
    }

    private void Update(FrameEvent frame)
    {
        if (_context is null || !_context.Network.IsServerActive) return;
        if (!_spawned)
        {
            _retryDelay -= frame.DeltaTime;
            if (_retryDelay > 0f) return;
            if (!TrySpawnWorkers()) _retryDelay = 2f;
            return;
        }

        foreach (var worker in _workers)
            UpdateWorker(worker, frame);
    }

    private bool TrySpawnWorkers()
    {
        var context = _context!;
        if (context.Unity.FindActiveGameObject(SiteRootName).IsNull) return false;
        if (FindSiteNodes().Count == 0) return false;

        var animatorComponents = context.Unity.FindComponents(
            "Assembly-CSharp.dll", string.Empty, "NPCAnimator", activeOnly: false);
        var candidates = animatorComponents
            .Select(context.Unity.GetGameObject)
            .DistinctBy(value => value.Pointer)
            .OrderByDescending(value =>
                context.Unity.GetName(value).Contains("Employee", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (candidates.Length == 0)
        {
            context.Log.Info("No loaded NPCAnimator prefab is available yet; retrying.");
            return false;
        }

        for (var index = 0; index < 2; ++index)
        {
            var spawn = new UnityVector3(Staging.X + (index == 0 ? -2f : 2f), Staging.Y, Staging.Z);
            var npc = context.Npcs.SpawnLocal(new NpcSpawnDefinition(
                candidates[index % candidates.Length],
                spawn,
                UnityQuaternion.Identity,
                Name: $"Deep Hollow Miner {index + 1}",
                RequireNpcAnimator: true,
                RequireNavigation: false));
            npc.SetIdleAnimation(index % 2);
            _workers.Add(new MinerWorker(npc, index * 0.65f));
        }
        _spawned = true;
        context.Log.Info("DEEP_HOLLOW_MINERS_READY: 2 physical workers spawned.");
        return true;
    }

    private void UpdateWorker(MinerWorker worker, FrameEvent frame)
    {
        if (!worker.Npc.IsSpawned) return;
        if (worker.Delay > 0f)
        {
            worker.Delay -= frame.DeltaTime;
            return;
        }

        if (worker.Target is null || !worker.Target.IsAlive ||
            worker.Target.PieceHealth.All(value => value <= 0))
        {
            worker.Target = SelectNearestNode(worker, worker.Npc.Transform.Position);
            worker.Mining = false;
            worker.StrokeTimer = 0f;
            worker.Npc.StopAction();
            if (worker.Target is null)
            {
                MoveTowards(worker, Staging, frame.DeltaTime);
                return;
            }
        }

        var targetPosition = _context!.Unity.GetTransform(worker.Target.GameObject).Position;
        var approach = new UnityVector3(targetPosition.X, Staging.Y, targetPosition.Z - 1.6f);
        if (DistanceSquared(worker.Npc.Transform.Position, approach) > 2.25f)
        {
            worker.Mining = false;
            worker.Npc.StopAction();
            MoveTowards(worker, approach, frame.DeltaTime);
            return;
        }

        if (!worker.Mining)
        {
            worker.Mining = true;
            worker.Npc.PlayAction(0);
            worker.StrokeTimer = 0.9f;
        }
        worker.StrokeTimer -= frame.DeltaTime;
        if (worker.StrokeTimer > 0f) return;
        worker.StrokeTimer = 1.75f;
        if (worker.Target.MineNextPieceServer())
        {
            worker.MinedPieces++;
            if (worker.MinedPieces == 1 || worker.MinedPieces % 10 == 0)
                _context.Log.Info(
                    $"DEEP_HOLLOW_MINED: worker={_context.Unity.GetName(worker.Npc.GameObject)}, " +
                    $"pieces={worker.MinedPieces}.");
        }
    }

    private void MoveTowards(MinerWorker worker, UnityVector3 target, float deltaTime)
    {
        var transform = worker.Npc.Transform;
        var position = transform.Position;
        var dx = target.X - position.X;
        var dy = target.Y - position.Y;
        var dz = target.Z - position.Z;
        var distance = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        if (distance < 0.01f) return;
        var step = MathF.Min(distance, 2.25f * deltaTime);
        var next = new UnityVector3(
            position.X + dx / distance * step,
            position.Y + dy / distance * step,
            position.Z + dz / distance * step);
        worker.Npc.Transform = transform with { Position = next };
    }

    private IMiningNode? SelectNearestNode(MinerWorker worker, UnityVector3 from)
    {
        var reserved = _workers
            .Where(other => !ReferenceEquals(other, worker) && other.Target is { IsAlive: true })
            .Select(other => other.Target!.GameObject.Pointer)
            .ToHashSet();
        return FindSiteNodes()
        .Where(node => node.IsAlive && node.PieceHealth.Any(value => value > 0))
        .Where(node => !reserved.Contains(node.GameObject.Pointer))
        .OrderBy(node => DistanceSquared(
            from,
            _context!.Unity.GetTransform(node.GameObject).Position))
        .FirstOrDefault();
    }

    private IReadOnlyList<IMiningNode> FindSiteNodes() => _context!.Content.MiningNodes
        .GetLoaded(activeOnly: true)
        .Where(node =>
        {
            var position = _context.Unity.GetTransform(node.GameObject).Position;
            return MathF.Abs(position.X - 4000f) < 35f &&
                   MathF.Abs(position.Z - 4005f) < 50f;
        })
        .ToArray();

    private static float DistanceSquared(UnityVector3 left, UnityVector3 right)
    {
        var x = left.X - right.X;
        var y = left.Y - right.Y;
        var z = left.Z - right.Z;
        return x * x + y * y + z * z;
    }

    private sealed class MinerWorker(INpc npc, float delay)
    {
        public INpc Npc { get; } = npc;
        public float Delay { get; set; } = delay;
        public IMiningNode? Target { get; set; }
        public bool Mining { get; set; }
        public float StrokeTimer { get; set; }
        public int MinedPieces { get; set; }
    }
}
