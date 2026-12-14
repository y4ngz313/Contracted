namespace Y4NGZCompany.Contracts.WasteDisposal
{
    internal struct IncineratorDoorTransition
    {
        private bool _initialized;
        private bool _open;

        internal bool ChangeTo(bool open)
        {
            bool changed = _initialized && _open != open;
            _initialized = true;
            _open = open;
            return changed;
        }
    }
}
