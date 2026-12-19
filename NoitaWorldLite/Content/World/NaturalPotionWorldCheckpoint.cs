using System;
using System.Threading.Tasks;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.ID;
using Terraria.IO;

namespace NoitaWorld.Content.World;

internal static class NaturalPotionWorldCheckpoint
{

	internal static NaturalPotionDiskReader.Claim Expect(NaturalPotionClaim claim) =>
		new(claim.World, claim.Source, claim.Owner, claim.Transaction, claim.Stage switch {
			NaturalPotionDeliveryStage.Reserved => NaturalPotionDiskReader.Stage.Reserved,
			NaturalPotionDeliveryStage.MayDeliver => NaturalPotionDiskReader.Stage.MayDeliver,
			NaturalPotionDeliveryStage.Paid => NaturalPotionDiskReader.Stage.Paid,
			_ => throw new ArgumentOutOfRangeException(nameof(claim)),
		}, claim.Payload, claim.Container, claim.BeforeEpoch);

	internal static bool IsCurrentOld(NaturalPotionClaim claim, NaturalPotionDiskReader.Prior prior) =>
		!NativeGoldSaving.Active && Main.ActiveWorldFileData is { IsCloudSave: false } file && file.UniqueId == claim.World &&
		NaturalPotionDiskReader.Read(file.Path, Expect(claim), NativeGoldSaving.LastCaptureFrame, prior).State ==
			NaturalPotionDiskReader.State.ProvedOld;

	/// <summary>Run the ordinary dedicated world save, letting its existing hook capture the claims on the owner update.</summary>
	internal static Task<NaturalPotionDiskReader.Result> Save(NaturalPotionClaim claim,
		NaturalPotionDiskReader.Prior? prior = null)
	{
		if ((Main.netMode != NetmodeID.SinglePlayer && !Main.dedServ) || !Program.IsMainThread ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || file.UniqueId != claim.World ||
			NaturalPotionClaims.Find(claim.Source) != claim)
			return Task.FromResult(new NaturalPotionDiskReader.Result(NaturalPotionDiskReader.State.Unknown,
				"Unexpected world, thread or claim"));
		int mode = Main.netMode;
		string path = file.Path;
		var expected = Expect(claim);
		return Task.Run(() => {
			lock (WorldPotionCustody.NativeSaveGate) {
				if (Main.ActiveWorldFileData != file || Main.netMode != mode)
					return new NaturalPotionDiskReader.Result(NaturalPotionDiskReader.State.Unknown, "World changed");
				try {
					var baseline = prior ?? (claim.Stage == NaturalPotionDeliveryStage.MayDeliver
						? NaturalPotionDiskReader.Read(path, expected, 0).RecoverablePrior : null);
					WorldFile.SaveWorld();
					return NaturalPotionDiskReader.Read(path, expected, NativeGoldSaving.LastCaptureFrame, baseline);
				}
				catch (Exception error) when (error is not OutOfMemoryException) {
					return new NaturalPotionDiskReader.Result(NaturalPotionDiskReader.State.Unknown,
						$"World save could not be verified: {error.GetType().Name}");
				}
			}
		});
	}
}
