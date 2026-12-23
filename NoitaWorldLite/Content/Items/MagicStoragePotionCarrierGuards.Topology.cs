using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

public sealed partial class MagicStoragePotionCarrierGuards
{
	private Type _unitType, _heartType, _centerType, _componentTile, _connectorTile;
	private Func<Point16, IEnumerable<Point16>> _adjacent;
	private MethodInfo _localCenter;
	private PropertyInfo _storageCenterProp;
	private FieldInfo _managerField, _managerCenter, _managerFoundHeart, _managerComponents, _componentLocation, _assignedNetwork;
	private Func<Player, int, bool> _canAccessNetwork;
	private int _networkDenied;
	private Func<TileEntity, bool> _potionEvidencePending;
	private Action<TileEntity> _heartRetired;
	private bool _tileHook;
	[ThreadStatic] private static int _checkingLink;

	internal void BindPotionTopology(Func<TileEntity, bool> evidencePending, Action<TileEntity> heartRetired)
	{
		_potionEvidencePending = evidencePending;
		_heartRetired = heartRetired;
	}

	private void BindTopology(Assembly code, Type unit, Type heart)
	{
		_unitType = unit;
		_heartType = heart;
		_centerType = code.GetType("MagicStorage.Components.TEStorageCenter", true);
		_componentTile = code.GetType("MagicStorage.Components.StorageComponent", true);
		_connectorTile = code.GetType("MagicStorage.Components.StorageConnector", true);
		Type component = code.GetType("MagicStorage.Components.TEStorageComponent", true);
		Type manager = _centerType.GetNestedType("ConnectedComponentManager", BindingFlags.Public | BindingFlags.NonPublic)
			?? throw new MissingMemberException(_centerType.FullName, "ConnectedComponentManager");
		Type managerComponent = manager.GetNestedType("Component", BindingFlags.Public | BindingFlags.NonPublic)
			?? throw new MissingMemberException(manager.FullName, "Component");
		_adjacent = component.GetMethod("AdjacentComponents", HostMethods, null, [typeof(Point16)], null)
			.CreateDelegate<Func<Point16, IEnumerable<Point16>>>();
		_localCenter = Method(component, "GetLocalCenter", 0);
		_storageCenterProp = component.GetProperty("StorageCenter", HostMethods)
			?? throw new MissingMemberException(component.FullName, "StorageCenter");
		_managerField = _centerType.GetField("_manager", HostMethods)
			?? throw new MissingFieldException(_centerType.FullName, "_manager");
		_managerCenter = manager.GetField("_center", HostMethods)
			?? throw new MissingFieldException(manager.FullName, "_center");
		_managerFoundHeart = manager.GetField("_foundHeart", HostMethods)
			?? throw new MissingFieldException(manager.FullName, "_foundHeart");
		_managerComponents = manager.GetField("_components", HostMethods)
			?? throw new MissingFieldException(manager.FullName, "_components");
		_componentLocation = managerComponent.GetField("location", HostMethods)
			?? throw new MissingFieldException(managerComponent.FullName, "location");
		Attach(manager, "Link", 1, PatchLink);
		Attach(heart, "OnKill", 0, PatchHeartRetired);
		BindNetworkRules(code, component);
		On_WorldGen.KillTile += RetainLinkedUnit;
		_tileHook = true;
	}

	private void UnbindTopology()
	{
		if (_tileHook) On_WorldGen.KillTile -= RetainLinkedUnit;
		_tileHook = false;
		_potionEvidencePending = null;
		_heartRetired = null;
		_unitType = _heartType = _centerType = _componentTile = _connectorTile = null;
		_adjacent = null;
		_localCenter = null;
		_storageCenterProp = null;
		_managerField = _managerCenter = _managerFoundHeart = _managerComponents = _componentLocation = _assignedNetwork = null;
		_canAccessNetwork = null;
	}

	private bool ProtectedUnit(TileEntity unit) =>
		Reserved(unit) || _potionEvidencePending?.Invoke(unit) == true || Items(unit).Any(PotionStorageExchange.IsManaged);

	// Inspect Magic Storage component graphs via raw fields instead of GetHeart()/GetStorageUnits()/GetRealStorageUnitEntities().
	// Those native getters call ConnectedComponentManager.ResolveComponents() -> Link(), which re-enters PatchLink during world load
	// (e.g. TERemoteAccess.LoadData -> GetStorageHeart -> ResolveComponents -> Link -> ConflictingLink -> stack overflow).
	private IEnumerable<TileEntity> PeekDirectComponents(TileEntity center)
	{
		if (center == null || _managerField.GetValue(center) is not { } manager ||
			_managerComponents.GetValue(manager) is not IList components)
			yield break;
		for (int i = 0; i < components.Count; i++) {
			if (components[i] is not { } entry) continue;
			Point16 location = (Point16)_componentLocation.GetValue(entry);
			if (TileEntity.ByPosition.TryGetValue(location, out var entity))
				yield return entity;
		}
	}

	private IEnumerable<TileEntity> UnitsAt(TileEntity center)
	{
		if (center == null) yield break;
		var seen = new HashSet<TileEntity>();
		foreach (var entity in PeekDirectComponents(center)) {
			if (_unitType.IsInstanceOfType(entity) && seen.Add(entity))
				yield return entity;
			else if (_heartType.IsInstanceOfType(center) && _centerType.IsInstanceOfType(entity) &&
				!_heartType.IsInstanceOfType(entity)) {
				foreach (var remoteEntity in PeekDirectComponents(entity))
					if (_unitType.IsInstanceOfType(remoteEntity) && seen.Add(remoteEntity))
						yield return remoteEntity;
			}
		}
	}

	private TileEntity HeartOf(TileEntity component)
	{
		if (component == null) return null;
		if (_heartType.IsInstanceOfType(component)) return component;
		TileEntity center = _centerType.IsInstanceOfType(component)
			? component
			: _localCenter.Invoke(component, null) as TileEntity;
		if (center == null) return null;
		if (_heartType.IsInstanceOfType(center)) return center;
		if (_managerField.GetValue(center) is { } manager) {
			Point16 found = (Point16)_managerFoundHeart.GetValue(manager);
			if (found.X >= 0 && found.Y >= 0 && found != center.Position &&
				TileEntity.ByPosition.TryGetValue(found, out var heart) && _heartType.IsInstanceOfType(heart))
				return heart;
		}
		Point16 linked = (Point16)_storageCenterProp.GetValue(center);
		return linked.X >= 0 && linked.Y >= 0 && linked != center.Position &&
			TileEntity.ByPosition.TryGetValue(linked, out var remoteHeart) && _heartType.IsInstanceOfType(remoteHeart)
			? remoteHeart
			: null;
	}

	private void RetainLinkedUnit(On_WorldGen.orig_KillTile original, int x, int y, bool fail, bool effectOnly, bool noItem)
	{
		if (!fail && !effectOnly && WorldGen.InWorld(x, y, 3) && Main.tile[x, y].HasTile &&
			TileLoader.GetTile(Main.tile[x, y].TileType) is ModTile tile &&
			(_connectorTile.IsInstanceOfType(tile) || _componentTile.IsInstanceOfType(tile))) {
			var current = Main.tile[x, y];
			Point16 cut = _connectorTile.IsInstanceOfType(tile) ? new(x, y) :
				new(x - (current.TileFrameX % 36 == 18 ? 1 : 0), y - (current.TileFrameY % 36 == 18 ? 1 : 0));
			if (CutBreaksOwnership(cut)) {
				RuntimeDiagnostics.Observer?.Event("magic_storage_carrier_topology_blocked", new { cut.X, cut.Y });
				fail = true;
			}
		}
		original(x, y, fail, effectOnly, noItem);
	}

	private bool CutBreaksOwnership(Point16 cut)
	{
		TileEntity.ByPosition.TryGetValue(cut, out var entity);
		if (entity != null && _unitType.IsInstanceOfType(entity) && ProtectedUnit(entity))
			return true;
		if (entity != null && _centerType.IsInstanceOfType(entity) &&
			(_potionEvidencePending?.Invoke(entity) == true || UnitsAt(entity).Any(ProtectedUnit)))
			return true;
		foreach (Point16 point in Connected(cut, null)) {
			if (!TileEntity.ByPosition.TryGetValue(point, out var unit) || !_unitType.IsInstanceOfType(unit) || !ProtectedUnit(unit))
				continue;
			var center = (TileEntity)_localCenter.Invoke(unit, null);
			if (center != null && !Connected(unit.Position, cut).Contains(center.Position))
				return true;
		}
		return false;
	}

	private HashSet<Point16> Connected(Point16 start, Point16? except)
	{
		var seen = new HashSet<Point16> { start };
		var next = new Queue<Point16>();
		next.Enqueue(start);
		while (next.TryDequeue(out var current)) {
			foreach (Point16 adjacent in _adjacent(current))
				if (adjacent != except && WorldGen.InWorld(adjacent.X, adjacent.Y, 3) && seen.Add(adjacent))
					next.Enqueue(adjacent);
		}
		return seen;
	}

	private bool ConflictingLink(object manager, TileEntity component)
	{
		if (_checkingLink > 0 || component == null || Main.netMode == NetmodeID.MultiplayerClient ||
			!TileEntity.ByPosition.TryGetValue(component.Position, out var current) || !ReferenceEquals(component, current))
			return false;
		_checkingLink++;
		try {
			var center = (TileEntity)_managerCenter.GetValue(manager);
			if (center == null) return false;
			if (_unitType.IsInstanceOfType(component)) {
				if (!ProtectedUnit(component)) return false;
				var old = (TileEntity)_localCenter.Invoke(component, null);
				return old != null && !ReferenceEquals(old, center) &&
					(Reserved(component) || !ReferenceEquals(HeartOf(old), HeartOf(center)));
			}
			if (!_centerType.IsInstanceOfType(component) || ReferenceEquals(component, center)) return false;
			// A remote Center can adopt a Heart in either orientation of the native pair.
			var remote = _heartType.IsInstanceOfType(center) ? component : center;
			var heart = _heartType.IsInstanceOfType(center) ? center : component;
			if (!_heartType.IsInstanceOfType(heart) || _heartType.IsInstanceOfType(remote) ||
				HeartOf(remote) is not { } previous || ReferenceEquals(previous, heart))
				return false;
			return UnitsAt(remote).Any(ProtectedUnit);
		}
		finally {
			_checkingLink--;
		}
	}

	private void PatchLink(ILContext il)
	{
		var cursor = new ILCursor(il);
		var permitted = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<object, TileEntity, bool>>(ConflictingLink);
		cursor.Emit(OpCodes.Brfalse, permitted);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(permitted);
	}

	private void PatchHeartRetired(ILContext il)
	{
		var cursor = new ILCursor(il);
		foreach (var ret in il.Body.Instructions.Where(instruction => instruction.OpCode == OpCodes.Ret).ToArray()) {
			cursor.Goto(ret, MoveType.AfterLabel);
			cursor.Emit(OpCodes.Ldarg_0);
			cursor.EmitDelegate<Action<TileEntity>>(heart => {
				if (Main.netMode != NetmodeID.MultiplayerClient) _heartRetired?.Invoke(heart);
			});
		}
	}
	private void BindNetworkRules(Assembly code, Type component)
	{
		Type security = code.GetType("MagicStorage.Common.Systems.SecuritySystem", true);
		Type net = code.GetType("MagicStorage.NetHelper", true);
		_assignedNetwork = component.GetField("assignedNetwork", HostMethods);
		_canAccessNetwork = Method(security, "CanPlayerAccessImmediately", 2).CreateDelegate<Func<Player, int, bool>>();
		_networkDenied = Convert.ToInt32(Enum.Parse(Method(security, "ServerAssignNetwork", 3).ReturnType, "UnauthorizedAccess"));
		Attach(security, "ServerAssignNetwork", 3, PatchNetworkAssignment);
		Attach(net, "ReceiveStorageComponentNetwork", 2, PatchNetworkProjection);
	}

	private bool ProtectsNetwork(TileEntity component)
	{
		if (_unitType.IsInstanceOfType(component) && ProtectedUnit(component)) return true;
		return HeartOf(component) is { } heart && (_potionEvidencePending?.Invoke(heart) == true || UnitsAt(heart).Any(ProtectedUnit));
	}

	private bool DeniedNetworkAssignment(Player player, TileEntity heart, int proposed)
	{
		if (!ProtectsNetwork(heart)) return false;
		int current = (int)_assignedNetwork.GetValue(heart);
		return !_canAccessNetwork(player, current) || !_canAccessNetwork(player, proposed);
	}

	private void PatchNetworkAssignment(ILContext il)
	{
		Instruction call = il.Body.Instructions.SingleOrDefault(op => op.OpCode == OpCodes.Call &&
			op.Operand is MethodReference { Name: "ReportSecurityNetworkAssignment" })
			?? il.Body.Instructions.Single(op => op.OpCode == OpCodes.Call &&
				op.Operand is MethodReference { Name: "ChangeNetworkAssignments" });
		Instruction argId = call.Previous;
		Instruction heartLoad = argId?.Previous;
		Instruction playerLoad = heartLoad?.Previous;
		if (argId == null || !argId.MatchLdarg(2) ||
			heartLoad == null || !heartLoad.MatchLdloc(out int heartLocal) ||
			playerLoad == null || !playerLoad.MatchLdloc(out int playerLocal))
			throw new InvalidDataException("Unexpected Magic Storage security network assignment.");
		var cursor = new ILCursor(il);
		cursor.Goto(playerLoad, MoveType.AfterLabel);
		var proceed = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[playerLocal]);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[heartLocal]);
		cursor.Emit(OpCodes.Ldarg_2);
		cursor.EmitDelegate<Func<Player, TileEntity, int, bool>>(DeniedNetworkAssignment);
		cursor.Emit(OpCodes.Brfalse, proceed);
		cursor.Emit(OpCodes.Ldc_I4, _networkDenied);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(proceed);
	}

	private void PatchNetworkProjection(ILContext il)
	{
		Instruction store = il.Body.Instructions.Single(op => op.OpCode == OpCodes.Stfld &&
			op.Operand is FieldReference { Name: "assignedNetwork" });
		Instruction componentLoad = store.Previous?.Previous;
		if (componentLoad == null || !componentLoad.MatchLdloc(out int componentLocal) || store.Next == null)
			throw new InvalidDataException("Unexpected Magic Storage network projection.");
		var cursor = new ILCursor(il);
		cursor.Goto(componentLoad, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[componentLocal]);
		cursor.EmitDelegate<Func<TileEntity, bool>>(component =>
			Main.netMode == NetmodeID.Server && ProtectsNetwork(component));
		cursor.Emit(OpCodes.Brtrue, il.DefineLabel(store.Next));
	}
}
