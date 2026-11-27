namespace MultiLock
{
    /// <summary>
    /// Author switches, fixed at compile time. Players can't change these (no cfg, no console).
    /// </summary>
    public static class Features
    {
        /// <summary>
        /// Officer lock reports in chat ("Unable to lock Track X - possible jamming").
        /// false = off for everyone; the cfg setting and the console command can't turn it on.
        /// </summary>
        public const bool AllowLockReports = true;
    }
}
