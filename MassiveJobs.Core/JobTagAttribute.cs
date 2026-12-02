using System;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The tag a job is registered under: the name its messages carry. Messages already in a queue reach the job only
    /// while it keeps its tag, so with an explicit tag the class can be renamed or moved freely. Without one, the tag is
    /// the class's full name (namespace and class, no assembly).
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class JobTagAttribute : Attribute
    {
        public JobTagAttribute(string tag)
        {
            Tag = tag;
        }

        public string Tag { get; }
    }
}
