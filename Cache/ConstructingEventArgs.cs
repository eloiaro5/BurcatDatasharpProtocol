using System;
using System.Reflection;

namespace BurcatProtocol.Cache
{
    /// <summary>A matching constructor candidate before invocation. Set CalledConstructor to null to reject it.</summary>
    public class AtConstructingEventArgs(Type objectType, IBurcatObject?[] parameters, ConstructorInfo calledConstructor)
    {
        public Type ObjectType { get; } = objectType;
        public IBurcatObject?[] Parameters { get; set; } = parameters;
        public ConstructorInfo? CalledConstructor { get; set; } = calledConstructor;
    }
    public class BeforeConstructingEventArgs(Type objectType, IBurcatObject?[] parameters)
    {
        public Type ObjectType { get; } = objectType;
        public IBurcatObject?[] Parameters { get; set; } = parameters;
    }

    public class AfterConstructingEventArgs(Type objectType, IBurcatObject?[] parameters, ConstructorInfo? calledConstructor, IBurcatObject? constructedObject)
    {
        public Type ObjectType { get; } = objectType;
        public IBurcatObject?[] Parameters { get; } = parameters;
        public ConstructorInfo? CalledConstructor { get; } = calledConstructor;
        public IBurcatObject? ConstructedObject { get; } = constructedObject;
    }
}
