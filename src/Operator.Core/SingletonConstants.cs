namespace SingletonOperator.Core;

public static class SingletonConstants
{
    public const string Group = "odickins.github.io";
    public const string Version = "v1";
    public const string Kind = "Singleton";
    public const string Plural = "singletons";
    public const string ApiVersion = Group + "/" + Version;

    /// <summary>
    /// resource.Quantity syntax without a sign: digits with optional fraction, then a binary SI
    /// (Ki..Ei), decimal SI (n,u,m,k,M,G,T,P,E) or decimal exponent suffix.
    /// </summary>
    public const string QuantityPattern =
        @"^(([0-9]+(\.[0-9]*)?)|(\.[0-9]+))(([KMGTPE]i)|[numkMGTPE]|([eE][+-]?(([0-9]+(\.[0-9]*)?)|(\.[0-9]+))))?$";

    /// <summary>Label on every pod and claim the operator creates; the value is the Singleton name.</summary>
    public const string SingletonLabel = "odickins.github.io/singleton";

    /// <summary>Annotation holding the hash of the effective pod spec.</summary>
    public const string TemplateHashAnnotation = "odickins.github.io/template-hash";

    public static class Phases
    {
        public const string Pending = "Pending";
        public const string Running = "Running";
        public const string Restarting = "Restarting";
        public const string Terminating = "Terminating";
        public const string Failed = "Failed";

        /// <summary>spec.suspend is true and there is no pod.</summary>
        public const string Suspended = "Suspended";
    }

    public static class Conditions
    {
        public const string Ready = "Ready";
        public const string PodScheduled = "PodScheduled";
        public const string StorageBound = "StorageBound";

        /// <summary>Each claim's owner references match its storage entry's retainOnDelete, and no other Singleton's reference is left on one.</summary>
        public const string ClaimOwnership = "ClaimOwnership";
    }
}
