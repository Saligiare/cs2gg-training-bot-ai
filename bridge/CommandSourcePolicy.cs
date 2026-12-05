namespace CS2GGTrainingAim;

internal static class CommandSourcePolicy {
    // point_servercommand in a local listen server carries the host's slot.
    // Dedicated/server console calls have no caller. Other players and bots
    // cannot drive the training controller even with a copied receipt nonce.
    public static bool Accepts(int? slot,bool valid,bool bot) => slot is null || (slot==0 && valid && !bot);
}
