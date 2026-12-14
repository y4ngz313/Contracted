namespace Y4NGZCompany.Contracts.ShadowRaid
{
    // The first copy lives in the existing network slot. Only extras are released by Update.
    internal struct ShadowRaidLootCopies
    {
        internal bool Configured { get; private set; }
        internal int Remaining { get; private set; }
        internal int Released { get; private set; }

        internal void Configure(int totalCopies)
        {
            if (Configured || totalCopies <= 0) return;
            Configured = true;
            Remaining = totalCopies - 1;
        }

        internal void CommitSpawn()
        {
            if (Remaining <= 0) return;
            Remaining--;
            Released++;
        }

        internal void Cancel() { Remaining = 0; }
    }
}
