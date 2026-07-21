using System.Runtime.InteropServices;
using OFS.Sdk;

namespace OFS.DeepHollow.Miners;

public sealed class DeepHollowMinersMod : IOFSMod
{
    private const string SiteRootName = "OFS Deep Hollow Site";
    private const string EntranceName = "Deep Hollow Entrance";
    private const string AssignmentId = "ofs.deep-hollow-miners:onsite";
    private const string AcquireMiningFieldTopic = "deep-hollow/mining-field/acquire";
    private const string ReleaseMiningFieldTopic = "deep-hollow/mining-field/release";
    private const int PiecesPerWorker = 24;
    private static readonly UnityVector3 Staging = new(4000f, 50.2f, 3970f);

    private readonly List<MinerWorker> _workers = [];
    private readonly List<string> _assignedEmployeeIds = [];
    private IModContext? _context;
    private IMechanic? _mechanic;
    private IComputerAppRegistration? _computerApp;
    private IGameplayPanel? _panel;
    private OperationState _state;
    private VehicleChoice? _selectedVehicle;
    private VanillaHiredEmployeeSnapshot? _firstEmployee;
    private VanillaHiredEmployeeSnapshot? _secondEmployee;
    private float _stateTime;
    private float _travelDuration;
    private UnityTransform _travelFrom;
    private UnityTransform _travelTo;
    private bool _staleAssignmentCleanupComplete;
    private bool _recallRequested;
    private bool _miningFieldLeaseHeld;

    public void Load(IModContext context)
    {
        _context = context;
        context.Events.SceneLoaded += OnSceneLoaded;
        context.Events.SceneUnloaded += OnSceneUnloaded;
        _mechanic = context.Mechanics.Register(new MechanicDefinition(
            "deep-hollow-onsite-operation",
            Update));
        context.Log.Info("Deep Hollow Onsite loaded; waiting for the Factory computer.");
    }

    public void Unload()
    {
        if (_context is not null)
        {
            _context.Events.SceneLoaded -= OnSceneLoaded;
            _context.Events.SceneUnloaded -= OnSceneUnloaded;
            FinishOperation(restoreVehicle: true);
        }
        _computerApp?.Dispose();
        _panel?.Dispose();
        _mechanic?.Dispose();
        _computerApp = null;
        _panel = null;
        _mechanic = null;
        _context = null;
    }

    private void OnSceneLoaded(SceneEvent scene)
    {
        if (!string.Equals(scene.Name, "Factory", StringComparison.Ordinal)) return;
        _computerApp?.Dispose();
        _computerApp = _context!.GameplayUi.RegisterComputerApp(new ComputerAppDefinition(
            "onsite-operations",
            "ONSITE OPERATIONS",
            ShowHome));
    }

    private void OnSceneUnloaded(SceneEvent scene)
    {
        if (!string.Equals(scene.Name, "Factory", StringComparison.Ordinal)) return;
        _computerApp = null;
        _panel = null;
    }

    private void Update(FrameEvent frame)
    {
        if (_context is null || !_context.Network.IsServerActive) return;
        CleanupStaleAssignments();
        switch (_state)
        {
            case OperationState.Idle:
                return;
            case OperationState.Boarding:
                UpdateBoarding(frame.DeltaTime);
                return;
            case OperationState.TravellingToSite:
                UpdateTravel(frame.DeltaTime, OperationState.Mining);
                return;
            case OperationState.Mining:
                UpdateMining(frame);
                return;
            case OperationState.LeavingSite:
                UpdateLeavingSite(frame.DeltaTime);
                return;
            case OperationState.Returning:
                UpdateTravel(frame.DeltaTime, OperationState.Disembarking);
                return;
            case OperationState.Disembarking:
                UpdateDisembarking(frame.DeltaTime);
                return;
        }
    }

    private void ShowHome()
    {
        var panel = PreparePanel(
            "Onsite Operations",
            _state == OperationState.Idle
                ? "Dispatch 1-2 hired miners to Deep Hollow with an available owned road vehicle."
                : FormatOperationStatus());
        if (_state == OperationState.Idle)
        {
            AddButton(panel, "new", "NEW ASSIGNMENT", ShowSiteSelection);
        }
        else
        {
            AddButton(panel, "status", "REFRESH STATUS", ShowHome);
            AddButton(panel, "recall", _recallRequested ? "RECALLING CREW" : "RECALL CREW", () => RequestRecall());
        }
        AddButton(panel, "close", "CLOSE", () => panel.Close(), closePanel: true);
        panel.Show();
    }

    private void ShowSiteSelection()
    {
        var available = !_context!.Unity.FindActiveGameObject(SiteRootName).IsNull;
        var panel = PreparePanel(
            "Choose Digsite",
            available
                ? "Deep Hollow is online and has live server-authoritative ore nodes."
                : "Deep Hollow is still initializing. Wait a moment and refresh.");
        if (available)
            AddButton(panel, "deep-hollow", "DEEP HOLLOW", ShowVehicleSelection);
        else
            AddButton(panel, "refresh", "REFRESH", ShowSiteSelection);
        AddButton(panel, "back", "BACK", ShowHome);
        panel.Show();
    }

    private void ShowVehicleSelection()
    {
        var vehicles = FindAvailableVehicles();
        var panel = PreparePanel(
            "Choose Vehicle",
            vehicles.Count == 0
                ? "No unoccupied road vehicle is available. Forklifts/Yale vehicles cannot be dispatched."
                : "Select an unoccupied player-owned road vehicle. Trucks carry two miners; the Golf Car carries one.");
        foreach (var vehicle in vehicles.Take(3))
        {
            var choice = vehicle;
            AddButton(panel, $"vehicle-{vehicle.Component.Pointer:X}",
                $"{vehicle.Name.ToUpperInvariant()} ({vehicle.Capacity} MINER{(vehicle.Capacity == 1 ? string.Empty : "S")})",
                () =>
                {
                    _selectedVehicle = choice;
                    _firstEmployee = null;
                    _secondEmployee = null;
                    ShowFirstMinerSelection();
                });
        }
        AddButton(panel, "back", "BACK", ShowSiteSelection);
        panel.Show();
    }

    private void ShowFirstMinerSelection()
    {
        var employees = FindAvailableMiners().Take(3).ToArray();
        var panel = PreparePanel(
            "Choose Miner",
            employees.Length == 0
                ? "No idle hired miner is available. Employees already assigned to Offsite Contracts are excluded."
                : "Choose the first hired miner for this operation.");
        foreach (var employee in employees)
        {
            var choice = employee;
            AddButton(panel, $"miner-{employee.QualifiedId}", employee.DisplayName.ToUpperInvariant(), () =>
            {
                _firstEmployee = choice;
                _secondEmployee = null;
                if (_selectedVehicle?.Capacity == 1) ShowConfirmation();
                else ShowSecondMinerSelection();
            });
        }
        AddButton(panel, "back", "BACK", ShowVehicleSelection);
        panel.Show();
    }

    private void ShowSecondMinerSelection()
    {
        var employees = FindAvailableMiners()
            .Where(value => value.QualifiedId != _firstEmployee?.QualifiedId)
            .Take(2)
            .ToArray();
        var panel = PreparePanel(
            "Add Second Miner",
            $"Selected: {_firstEmployee?.DisplayName}. Add a second miner, or continue with one.");
        foreach (var employee in employees)
        {
            var choice = employee;
            AddButton(panel, $"miner-{employee.QualifiedId}", employee.DisplayName.ToUpperInvariant(), () =>
            {
                _secondEmployee = choice;
                ShowConfirmation();
            });
        }
        AddButton(panel, "one", "CONTINUE WITH ONE", ShowConfirmation);
        AddButton(panel, "back", "BACK", ShowFirstMinerSelection);
        panel.Show();
    }

    private void ShowConfirmation()
    {
        var names = string.Join(", ", SelectedEmployees().Select(value => value.DisplayName));
        var panel = PreparePanel(
            "Confirm Dispatch",
            $"Deep Hollow | {_selectedVehicle?.Name}\nCrew: {names.Replace(", ", " + ", StringComparison.Ordinal)} | Auto-return after shift.");
        AddButton(panel, "dispatch", "DISPATCH", StartOperation);
        AddButton(panel, "miners", "CHANGE MINERS", ShowFirstMinerSelection);
        AddButton(panel, "vehicle", "CHANGE VEHICLE", ShowVehicleSelection);
        AddButton(panel, "back", "BACK", ShowHome);
        panel.Show();
    }

    private void StartOperation()
    {
        if (_context is null || _selectedVehicle is null || _firstEmployee is null) return;
        if (!IsVehicleAvailable(_selectedVehicle))
        {
            ShowVehicleSelection();
            return;
        }
        var employees = SelectedEmployees().ToArray();
        try
        {
            foreach (var employee in employees)
            {
                _context.Npcs.AssignHiredVanillaEmployeeServer(employee.QualifiedId, AssignmentId);
                _assignedEmployeeIds.Add(employee.QualifiedId);
            }
            AcquireMiningField();
            SpawnWorkers(employees);
            _state = OperationState.Boarding;
            _stateTime = 0f;
            _recallRequested = false;
            _panel?.Close(GameplayPanelCloseReason.Button);
            _context.Log.Info(
                $"ONSITE_DISPATCHED: site=Deep Hollow, vehicle={_selectedVehicle.Name}, crew={string.Join(",", _assignedEmployeeIds)}.");
        }
        catch (Exception exception)
        {
            _context.Log.Error(exception, "ONSITE_DISPATCH_FAILED");
            FinishOperation(restoreVehicle: true);
            ShowHome();
        }
    }

    private void SpawnWorkers(IReadOnlyList<VanillaHiredEmployeeSnapshot> employees)
    {
        var candidates = _context!.Unity.FindComponents(
                "Assembly-CSharp.dll", string.Empty, "NPCAnimator", activeOnly: false)
            .Select(_context.Unity.GetGameObject)
            .DistinctBy(value => value.Pointer)
            .ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException("No physical NPC visual is loaded for the onsite crew.");
        var vehiclePosition = _selectedVehicle!.GameObject.IsNull
            ? UnityVector3.Zero
            : _context.Unity.GetTransform(_selectedVehicle.GameObject).Position;
        for (var index = 0; index < employees.Count; ++index)
        {
            var spawn = new UnityVector3(
                vehiclePosition.X - 3f + index * 1.5f,
                vehiclePosition.Y,
                vehiclePosition.Z - 2f);
            var npc = _context.Npcs.SpawnLocal(new NpcSpawnDefinition(
                candidates[index % candidates.Length],
                spawn,
                UnityQuaternion.Identity,
                Name: employees[index].DisplayName,
                RequireNpcAnimator: true));
            npc.SetIdleAnimation(index % 2);
            _workers.Add(new MinerWorker(npc, employees[index], index * 0.35f));
        }
    }

    private void UpdateBoarding(float deltaTime)
    {
        if (_selectedVehicle is null || !IsVehicleAvailable(_selectedVehicle))
        {
            RequestRecall();
            return;
        }
        var position = _context!.Unity.GetTransform(_selectedVehicle.GameObject).Position;
        var allBoarded = true;
        for (var index = 0; index < _workers.Count; ++index)
        {
            var target = new UnityVector3(position.X + index * 0.8f, position.Y, position.Z - 0.8f);
            if (DistanceSquared(_workers[index].Npc.Transform.Position, target) > 0.64f)
            {
                allBoarded = false;
                MoveTowards(_workers[index], target, deltaTime);
            }
        }
        if (!allBoarded) return;
        foreach (var worker in _workers) _context.Unity.SetActive(worker.Npc.GameObject, false);
        var entrance = _context.Unity.FindActiveGameObject(EntranceName);
        if (entrance.IsNull)
        {
            RequestRecall();
            return;
        }
        BeginTravel(_context.Unity.GetTransform(entrance).Position, returning: false);
    }

    private void BeginTravel(UnityVector3 destination, bool returning)
    {
        _travelFrom = _context!.Unity.GetTransform(_selectedVehicle!.GameObject);
        _travelTo = _travelFrom with { Position = destination };
        var distance = MathF.Sqrt(DistanceSquared(_travelFrom.Position, destination));
        _travelDuration = Math.Clamp(distance / 7.5f, 4f, 24f);
        _stateTime = 0f;
        _state = returning ? OperationState.Returning : OperationState.TravellingToSite;
    }

    private void UpdateTravel(float deltaTime, OperationState nextState)
    {
        if (_selectedVehicle is null) return;
        _stateTime += deltaTime;
        var t = Math.Clamp(_stateTime / _travelDuration, 0f, 1f);
        var eased = t * t * (3f - 2f * t);
        var from = _travelFrom.Position;
        var to = _travelTo.Position;
        var position = new UnityVector3(
            from.X + (to.X - from.X) * eased,
            from.Y + (to.Y - from.Y) * eased,
            from.Z + (to.Z - from.Z) * eased);
        _context!.Unity.SetTransform(
            _selectedVehicle.GameObject,
            _travelFrom with { Position = position });
        if (t < 1f) return;
        _context.Unity.SetTransform(_selectedVehicle.GameObject, _travelTo);
        _stateTime = 0f;
        _state = nextState;
        if (nextState == OperationState.Mining)
        {
            for (var index = 0; index < _workers.Count; ++index)
            {
                var worker = _workers[index];
                worker.Npc.Transform = worker.Npc.Transform with
                {
                    Position = new UnityVector3(Staging.X - 1f + index * 2f, Staging.Y, Staging.Z)
                };
                _context.Unity.SetActive(worker.Npc.GameObject, true);
            }
            _context.Log.Info("ONSITE_ARRIVED: crew entered Deep Hollow and began mining.");
        }
        else if (nextState == OperationState.Disembarking)
        {
            var vehiclePosition = _travelTo.Position;
            for (var index = 0; index < _workers.Count; ++index)
            {
                var worker = _workers[index];
                worker.Npc.Transform = worker.Npc.Transform with
                {
                    Position = new UnityVector3(
                        vehiclePosition.X - 1f + index * 1.5f,
                        vehiclePosition.Y,
                        vehiclePosition.Z - 1.5f)
                };
                _context.Unity.SetActive(worker.Npc.GameObject, true);
            }
        }
    }

    private void UpdateMining(FrameEvent frame)
    {
        if (_recallRequested)
        {
            _state = OperationState.LeavingSite;
            return;
        }
        foreach (var worker in _workers) UpdateWorker(worker, frame);
        if (_workers.Count > 0 && _workers.All(value => value.MinedPieces >= PiecesPerWorker))
        {
            RequestRecall(showPanel: false);
            return;
        }
        var nodes = FindSiteNodes();
        if (nodes.Count == 0)
        {
            _stateTime += frame.DeltaTime;
            if (_stateTime >= 15f)
            {
                _context!.Log.Warning("ONSITE_NO_NODES: Deep Hollow did not expose mining nodes within 15 seconds; recalling crew.");
                RequestRecall(showPanel: false);
            }
            return;
        }
        _stateTime = 0f;
        if (nodes.All(node => node.PieceHealth.All(value => value <= 0)))
            RequestRecall(showPanel: false);
    }

    private void UpdateWorker(MinerWorker worker, FrameEvent frame)
    {
        if (!worker.Npc.IsSpawned || worker.MinedPieces >= PiecesPerWorker) return;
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
            if (worker.Target is null) return;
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
        if (!worker.Target.MineNextPieceServer()) return;
        worker.MinedPieces++;
        if (worker.MinedPieces == 1 || worker.MinedPieces % 8 == 0)
            _context.Log.Info(
                $"ONSITE_MINED: employee={worker.Employee.QualifiedId}, pieces={worker.MinedPieces}.");
    }

    private void RequestRecall(bool showPanel = true)
    {
        if (_state == OperationState.Idle) return;
        _recallRequested = true;
        if (_state is OperationState.Boarding or OperationState.TravellingToSite)
        {
            foreach (var worker in _workers) _context!.Unity.SetActive(worker.Npc.GameObject, false);
            BeginTravel(_selectedVehicle!.OriginalTransform.Position, returning: true);
        }
        else if (_state == OperationState.Mining)
        {
            _state = OperationState.LeavingSite;
        }
        if (showPanel) ShowHome();
    }

    private void UpdateLeavingSite(float deltaTime)
    {
        var ready = true;
        foreach (var worker in _workers)
        {
            worker.Npc.StopAction();
            if (DistanceSquared(worker.Npc.Transform.Position, Staging) > 1f)
            {
                ready = false;
                MoveTowards(worker, Staging, deltaTime);
            }
        }
        if (!ready) return;
        foreach (var worker in _workers) _context!.Unity.SetActive(worker.Npc.GameObject, false);
        BeginTravel(_selectedVehicle!.OriginalTransform.Position, returning: true);
    }

    private void UpdateDisembarking(float deltaTime)
    {
        _stateTime += deltaTime;
        if (_stateTime < 2.5f) return;
        _context!.Log.Info("ONSITE_RETURNED: crew and vehicle returned to the factory.");
        var refreshPanel = _panel is { IsAlive: true, Visible: true };
        FinishOperation(restoreVehicle: true);
        if (refreshPanel) ShowHome();
    }

    private void FinishOperation(bool restoreVehicle)
    {
        if (_context is null) return;
        if (restoreVehicle && _selectedVehicle is not null && !_selectedVehicle.GameObject.IsNull)
        {
            try { _context.Unity.SetTransform(_selectedVehicle.GameObject, _selectedVehicle.OriginalTransform); }
            catch (Exception exception) { _context.Log.Warning($"Could not restore onsite vehicle: {exception.Message}"); }
        }
        foreach (var worker in _workers)
        {
            try { worker.Npc.Dispose(); }
            catch { }
        }
        _workers.Clear();
        foreach (var employeeId in _assignedEmployeeIds)
        {
            try { _context.Npcs.ReleaseHiredVanillaEmployeeServer(employeeId); }
            catch (Exception exception) { _context.Log.Warning($"Could not release employee '{employeeId}': {exception.Message}"); }
        }
        _assignedEmployeeIds.Clear();
        ReleaseMiningField();
        _selectedVehicle = null;
        _firstEmployee = null;
        _secondEmployee = null;
        _recallRequested = false;
        _stateTime = 0f;
        _state = OperationState.Idle;
    }

    private void CleanupStaleAssignments()
    {
        if (_staleAssignmentCleanupComplete || _state != OperationState.Idle) return;
        var stale = _context!.Npcs.FindHiredVanillaEmployees()
            .Where(value => string.Equals(
                value.ActiveOffsiteContractId, AssignmentId, StringComparison.Ordinal))
            .ToArray();
        foreach (var employee in stale)
            _context.Npcs.ReleaseHiredVanillaEmployeeServer(employee.QualifiedId);
        _staleAssignmentCleanupComplete = true;
        if (stale.Length > 0)
            _context.Log.Info($"ONSITE_RECOVERED: released {stale.Length} stale assignment(s).");
    }

    private IReadOnlyList<VehicleChoice> FindAvailableVehicles()
    {
        return _context!.Unity.FindComponents(
                "Assembly-CSharp.dll", string.Empty, "SCC_Network", activeOnly: true)
            .Select(component =>
            {
                var gameObject = _context.Unity.GetGameObject(component);
                var name = NormalizeVehicleName(_context.Unity.GetName(gameObject));
                var capacity = name.Contains("Golf", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                return new VehicleChoice(
                    component,
                    gameObject,
                    name,
                    capacity,
                    _context.Unity.GetTransform(gameObject));
            })
            .Where(value => !value.Name.Contains("Forklift", StringComparison.OrdinalIgnoreCase) &&
                            !value.Name.Contains("Yale", StringComparison.OrdinalIgnoreCase) &&
                            IsVehicleUnoccupied(value.Component))
            .OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private bool IsVehicleUnoccupied(UnityObject component)
    {
        var api = _context!.UnsafeIl2Cpp;
        var type = api.FindClass("Assembly-CSharp.dll", string.Empty, "SCC_Network");
        var driverMethod = api.FindMethod(type, "get_DriverPresent", 0);
        var occupantsMethod = api.FindMethod(type, "GetOccupantCount", 0);
        if (driverMethod == 0 || occupantsMethod == 0) return false;
        var driverBoxed = api.RuntimeInvoke(driverMethod, component.Pointer, 0);
        var driverValue = api.Unbox(driverBoxed);
        if (driverValue != 0 && Marshal.ReadByte(driverValue) != 0) return false;
        var occupantsBoxed = api.RuntimeInvoke(occupantsMethod, component.Pointer, 0);
        var occupantsValue = api.Unbox(occupantsBoxed);
        return occupantsValue != 0 && Marshal.ReadInt32(occupantsValue) == 0;
    }

    private bool IsVehicleAvailable(VehicleChoice vehicle) =>
        !vehicle.GameObject.IsNull &&
        FindAvailableVehicles().Any(value => value.Component.Pointer == vehicle.Component.Pointer);

    private IReadOnlyList<VanillaHiredEmployeeSnapshot> FindAvailableMiners() =>
        _context!.Npcs.FindHiredVanillaEmployees(idleOnly: true)
            .Where(value => value.Type == VanillaEmployeeType.Miner)
            .OrderBy(value => value.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private IEnumerable<VanillaHiredEmployeeSnapshot> SelectedEmployees()
    {
        if (_firstEmployee is not null) yield return _firstEmployee;
        if (_secondEmployee is not null) yield return _secondEmployee;
    }

    private IGameplayPanel PreparePanel(string title, string body)
    {
        if (_panel is null || !_panel.IsAlive)
            _panel = _context!.GameplayUi.CreatePanel(new GameplayPanelDefinition(
                "onsite-operations",
                title,
                body));
        else
        {
            _panel.Title = title;
            _panel.Body = body;
            _panel.ClearButtons();
        }
        return _panel;
    }

    private static void AddButton(
        IGameplayPanel panel,
        string id,
        string label,
        Action action,
        bool closePanel = false) =>
        panel.AddButton(new GameplayPanelButtonDefinition(id, label, action, closePanel));

    private string FormatOperationStatus()
    {
        var mined = _workers.Sum(value => value.MinedPieces);
        var crew = _workers.Count == 0
            ? string.Join(", ", SelectedEmployees().Select(value => value.DisplayName))
            : string.Join(", ", _workers.Select(value => value.Employee.DisplayName));
        return $"Deep Hollow | {_selectedVehicle?.Name} | {FormatState(_state)}\nCrew: {crew.Replace(", ", " + ", StringComparison.Ordinal)} | {mined} pieces mined";
    }

    private void AcquireMiningField()
    {
        if (_miningFieldLeaseHeld) return;
        _context!.Messages.Publish(
            AcquireMiningFieldTopic,
            ReadOnlyMemory<byte>.Empty,
            new ModMessagePublishOptions(TargetModId: "ofs.deep-hollow"));
        _miningFieldLeaseHeld = true;
    }

    private void ReleaseMiningField()
    {
        if (!_miningFieldLeaseHeld || _context is null) return;
        try
        {
            _context.Messages.Publish(
                ReleaseMiningFieldTopic,
                ReadOnlyMemory<byte>.Empty,
                new ModMessagePublishOptions(TargetModId: "ofs.deep-hollow"));
        }
        catch (Exception exception)
        {
            _context.Log.Warning($"Could not release the Deep Hollow mining-field lease: {exception.Message}");
        }
        _miningFieldLeaseHeld = false;
    }

    private static string NormalizeVehicleName(string name) =>
        name.EndsWith("(Clone)", StringComparison.OrdinalIgnoreCase)
            ? name[..^"(Clone)".Length].TrimEnd()
            : name;

    private static string FormatState(OperationState state) => state switch
    {
        OperationState.Boarding => "Boarding",
        OperationState.TravellingToSite => "Travelling to site",
        OperationState.Mining => "Mining",
        OperationState.LeavingSite => "Leaving site",
        OperationState.Returning => "Returning",
        OperationState.Disembarking => "Disembarking",
        _ => "Idle",
    };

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
        worker.Npc.Transform = transform with
        {
            Position = new UnityVector3(
                position.X + dx / distance * step,
                position.Y + dy / distance * step,
                position.Z + dz / distance * step)
        };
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

    private sealed class MinerWorker(
        INpc npc,
        VanillaHiredEmployeeSnapshot employee,
        float delay)
    {
        public INpc Npc { get; } = npc;
        public VanillaHiredEmployeeSnapshot Employee { get; } = employee;
        public float Delay { get; set; } = delay;
        public IMiningNode? Target { get; set; }
        public bool Mining { get; set; }
        public float StrokeTimer { get; set; }
        public int MinedPieces { get; set; }
    }

    private sealed record VehicleChoice(
        UnityObject Component,
        UnityObject GameObject,
        string Name,
        int Capacity,
        UnityTransform OriginalTransform);

    private enum OperationState
    {
        Idle,
        Boarding,
        TravellingToSite,
        Mining,
        LeavingSite,
        Returning,
        Disembarking,
    }
}
