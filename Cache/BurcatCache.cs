using BurcatProtocol.Annotations;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using static System.Collections.Specialized.BitVector32;

namespace BurcatProtocol.Cache
{
    /// <summary>
    /// Caches reflected Burcat fields, properties, constructors, and methods for faster protocol execution.
    /// </summary>
    /// <remarks>
    /// The cache stores compiled accessors and invokers used for object construction,
    /// field extraction, field assignment, and action execution. It also validates
    /// field values, method parameters, method results, and object state by using
    /// <see cref="ValidationAttribute"/> metadata.
    /// </remarks>
    public static class BurcatCache
    {
        /// <summary>
        /// Binding flags used to discover public Burcat fields and properties.
        /// </summary>
        public const BindingFlags PublicFieldsFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

        /// <summary>
        /// Binding flags used to discover public Burcat methods.
        /// </summary>
        public const BindingFlags PublicMehodsFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

        /// <summary>
        /// Binding flags used to discover public Burcat constructors.
        /// </summary>
        public const BindingFlags PublicConstructorsFlags = BindingFlags.Public | BindingFlags.Instance;

        private static ConcurrentDictionary<GuidList, ConcurrentDictionary<ObjectField, byte>> Fields { get; } = [];
        public static event EventHandler<FieldAdditionEventArgs>? FieldAddition;
        public static event EventHandler<PropertyAdditionEventArgs>? PropertyAddition;

        private static ConcurrentDictionary<GuidList, ConcurrentDictionary<ObjectMethod, byte>> Constructors { get; } = [];
        public static event EventHandler<ConstructorAdditionEventArgs>? ConstructorAddition;

        private static ConcurrentDictionary<GuidList, ConcurrentDictionary<GenericMethod, byte>> GenericMethods { get; } = [];
        private static ConcurrentDictionary<MethodKey, ConcurrentDictionary<ObjectMethod, byte>> Methods { get; } = [];
        public static event EventHandler<MethodAdditionEventArgs>? MethodAddition;

        /// <summary>
        /// Adds a field to the cache for a Burcat object type.
        /// </summary>
        /// <param name="objectType">The type that owns or exposes the field.</param>
        /// <param name="info">The field metadata to cache.</param>
        /// <returns><see langword="true"/> when the field was added; otherwise, <see langword="false"/>.</returns>
        public static bool AddToCache(Type objectType, FieldInfo info)
        {
            GuidList guid = GuidList.FromType(objectType);
            ConcurrentDictionary<ObjectField, byte> fields = Fields.GetOrAdd(guid, []);

            bool added = fields.TryAdd(new(info), 0);
            if (added) FieldAddition?.Invoke(null, new(objectType, info));
            return added;
        }

        /// <summary>
        /// Adds a field to the cache for a Burcat object's runtime type.
        /// </summary>
        /// <param name="objectBDP">The object whose runtime type owns or exposes the field.</param>
        /// <param name="info">The field metadata to cache.</param>
        /// <returns><see langword="true"/> when the field was added; otherwise, <see langword="false"/>.</returns>
        public static bool AddToCache(IBurcatObject objectBDP, FieldInfo info) => AddToCache(objectBDP.GetType(), info);

        /// <summary>
        /// Adds a property to the cache for a Burcat object type.
        /// </summary>
        /// <param name="objectType">The type that owns or exposes the property.</param>
        /// <param name="info">The property metadata to cache.</param>
        /// <returns><see langword="true"/> when the property was added; otherwise, <see langword="false"/>.</returns>
        public static bool AddToCache(Type objectType, PropertyInfo info)
        {
            GuidList guid = GuidList.FromType(objectType);
            ConcurrentDictionary<ObjectField, byte> fields = Fields.GetOrAdd(guid, []);

            bool added = fields.TryAdd(new(info), 0);
            if (added) PropertyAddition?.Invoke(null, new(objectType, info));
            return added;
        }

        /// <summary>
        /// Adds a property to the cache for a Burcat object's runtime type.
        /// </summary>
        /// <param name="objectBDP">The object whose runtime type owns or exposes the property.</param>
        /// <param name="info">The property metadata to cache.</param>
        /// <returns><see langword="true"/> when the property was added; otherwise, <see langword="false"/>.</returns>
        public static bool AddToCache(IBurcatObject objectBDP, PropertyInfo info) => AddToCache(objectBDP.GetType(), info);

        /// <summary>
        /// Adds a constructor to the cache for a Burcat object type.
        /// </summary>
        /// <param name="objectType">The type that owns the constructor.</param>
        /// <param name="info">The constructor metadata to cache.</param>
        /// <returns><see langword="true"/> when the constructor was added; otherwise, <see langword="false"/>.</returns>
        public static bool AddToCache(Type objectType, ConstructorInfo info)
        {
            GuidList guid = GuidList.FromType(objectType);
            ConcurrentDictionary<ObjectMethod, byte> constructors = Constructors.GetOrAdd(guid, []);

            bool added = constructors.TryAdd(new(info), 0);
            if (added) ConstructorAddition?.Invoke(null, new(objectType, info));
            return added;
        }

        /// <summary>
        /// Adds a method to the cache for a Burcat object type.
        /// </summary>
        /// <param name="objectType">The type that owns or exposes the method.</param>
        /// <param name="info">The method metadata to cache.</param>
        /// <returns><see langword="true"/> when the method was added; otherwise, <see langword="false"/>.</returns>
        public static bool AddToCache(Type objectType, MethodInfo info)
        {
            MethodKey key = new(GuidList.FromType(objectType), info);
            bool added;

            if (info.ContainsGenericParameters)
            {
                ConcurrentDictionary<GenericMethod, byte> methods = GenericMethods.GetOrAdd(key.ClassGuid, []);
                added = methods.TryAdd(new(info), 0);
            }
            else
            {
                ConcurrentDictionary<ObjectMethod, byte> methods = Methods.GetOrAdd(key, []);
                added = methods.TryAdd(new([], info), 0);
            }

            if (added) MethodAddition?.Invoke(null, new(objectType, info));
            return added;
        }

        private static ConcurrentDictionary<GuidList, byte> InCache { get; } = [];
        private static object CacheLock { get; } = new();

        /// <summary>
        /// Discovers and caches all public Burcat-invokable members for a type.
        /// </summary>
        /// <remarks>
        /// Members marked with <see cref="NotBurcatInvokableAttribute"/> are ignored.
        /// </remarks>
        /// <param name="objectType">The type to scan and cache.</param>
        public static void AddToCache(Type objectType)
        {
            GuidList guid = GuidList.FromType(objectType);
            if (!InCache.ContainsKey(guid))
                lock (CacheLock)
                    if (!InCache.ContainsKey(guid))
                    {
                        foreach (FieldInfo info in objectType.GetFields(PublicFieldsFlags).Where(f => f.GetCustomAttribute<NotBurcatInvokableAttribute>() is null)) AddToCache(objectType, info);
                        foreach (PropertyInfo info in objectType.GetProperties(PublicFieldsFlags).Where(f => f.GetCustomAttribute<NotBurcatInvokableAttribute>() is null)) AddToCache(objectType, info);
                        if (objectType.IsValueType || (objectType.IsClass && !objectType.IsAbstract)) foreach (ConstructorInfo info in objectType.GetConstructors(PublicConstructorsFlags).Where(f => f.GetCustomAttribute<NotBurcatInvokableAttribute>() is null)) AddToCache(objectType, info);
                        foreach (MethodInfo info in objectType.GetMethods(PublicMehodsFlags).Where(f => f.GetCustomAttribute<NotBurcatInvokableAttribute>() is null)) AddToCache(objectType, info);

                        InCache.TryAdd(guid, 0);
                    }
        }

        /// <summary>
        /// Checks whether a type has already been scanned into the cache.
        /// </summary>
        /// <param name="objectType">The type to check.</param>
        /// <returns><see langword="true"/> when type has already been scanned; otherwise, <see langword="false"/>.</returns>
        public static bool IsInCache(Type objectType) => InCache.ContainsKey(GuidList.FromType(objectType));

        /// <summary>
        /// Gets the cached readable fields and properties for a Burcat object.
        /// </summary>
        /// <param name="objectBDP">The object whose field values are read.</param>
        /// <returns>The readable protocol fields currently cached for the object's type.</returns>
        public static BurcatField[] GetFields(IBurcatObject objectBDP)
        {
            BeforeGettingFields?.Invoke(null, new(objectBDP));

            AfterGettingFieldsEventArgs eventArgs;
            if (Fields.TryGetValue(new(objectBDP), out ConcurrentDictionary<ObjectField, byte>? fields))
            {
                List<ObjectField> result = [..fields.Keys.Where(f => f.GetFunction is not null)];
                eventArgs = new(objectBDP, [.. result.Select(f => f.Member)!], [.. result.Select(f => new BurcatField(f.PublicName, BurcatTranslator.ObjectTranslate(f.GetFunction!(objectBDP))))]);
            }
            else eventArgs = new(objectBDP, [], []);

            AfterGettingFields?.Invoke(null, eventArgs);
            return eventArgs.ObtainedFields;
        }
        public static event EventHandler<BeforeGettingFieldsEventArgs>? BeforeGettingFields;
        public static event EventHandler<AfterGettingFieldsEventArgs>? AfterGettingFields;

        /// <summary>
        /// Sets a cached field or property value on a Burcat object.
        /// </summary>
        /// <param name="objectType">The type that owns or exposes the field.</param>
        /// <param name="objectBDP">The target object, or <see langword="null"/> for static fields.</param>
        /// <param name="field">The protocol field name and value to apply.</param>
        /// <param name="validate">Whether to validate the value before assigning it.</param>
        /// <returns><see langword="null"/> on success; otherwise, the protocol exception describing the failure.</returns>
        public static BurcatException? SetField(Type objectType, IBurcatObject? objectBDP, BurcatField field, bool validate = false)
        {
            BeforeSettingFieldEventArgs eventArgs = new(objectType, objectBDP, field, validate);
            BeforeSettingField?.Invoke(null, eventArgs);

            field = eventArgs.TargetField;
            validate = eventArgs.Validate;

            LinkedList<ValidationResult> validations = [];
            ObjectField same = new(objectType, field);
            BurcatException? result;

            bool? validated = null;
            MemberInfo? member = null;
            if (Fields[objectBDP is null ? GuidList.FromType(objectType) : new(objectBDP)].Keys.FirstOrDefault(k => k.CompareTo(same) == 0) is ObjectField f)
                if (f.SetAction is Action<object?, object?> action)
                {
                    member = f.Member;

                    object? value = field.Value;
                    bool invokable = true;

                    if (value is null && !f.CanBeNull) invokable = false;
                    else if (value is object fValue)
                    {
                        if (f.FieldType.IsAssignableFrom(fValue.GetType())) value = fValue;
                        else if (fValue is BurcatTranslation translation && BurcatTranslator.TryTranslate(translation, out value) && f.FieldType.IsAssignableFrom(fValue.GetType())) invokable = true;
                    }

                    if (invokable)
                    {
                        if (!validate || Validator.TryValidateValue(value, new ValidationContext(value ?? NothingInstance.Instance) { MemberName = f.PublicName }, validations, f.Validations))
                        {
                            action(objectBDP, value);
                            result = null;
                        }
                        else result = new BurcatValidationException($"Validation failed at field with name {field.Name} in {objectType.Name}.", innerException: new BurcatException(validations.First!.Value.ErrorMessage ?? "No validation error message provided."));

                        validated = validate;
                    }
                    else result = new BurcatException("The object cannot be converted to the field type.");
                }
                else result = new NotInBurcatCacheException($"Field with name {field.Name} in {objectType.Name} has no setter cached.");
            else result = new NotInBurcatCacheException($"Field with name {field.Name} in {objectType.Name} is not cached.");

            AfterSettingField?.Invoke(null, new(objectType, objectBDP, member, field, validated, result));
            return result;
        }
        public static event EventHandler<BeforeSettingFieldEventArgs>? BeforeSettingField;
        public static event EventHandler<AfterSettingFieldEventArgs>? AfterSettingField;

        /// <summary>
        /// Constructs a Burcat object from cached constructors and protocol parameters.
        /// </summary>
        /// <param name="objectType">The type to construct.</param>
        /// <param name="parameters">The protocol constructor parameters.</param>
        /// <returns>The constructed object, or <see langword="null"/> when the constructor returns a null value.</returns>
        /// <exception cref="InvalidOperationException">Thrown when no cached constructor can accept the provided parameters.</exception>
        public static IBurcatObject? Construct(Type objectType, IBurcatObject?[] parameters)
        {
            BeforeConstructingEventArgs eventArgs = new(objectType, parameters);
            BeforeConstructing?.Invoke(null, eventArgs);
            parameters = eventArgs.Parameters;
            IBurcatObject?[] constructedParameters = parameters;

            IBurcatObject?[]? ApplyCandidate(ObjectMethod candidate, IBurcatObject? target, IBurcatObject?[] values)
            {
                IBurcatObject?[]? edited = ApplyConstructor(candidate, target, values);
                if (edited is not null) constructedParameters = edited;
                return edited;
            }

            if (Constructors.TryGetValue(GuidList.FromType(objectType), out ConcurrentDictionary<ObjectMethod, byte>? constructors))
            {
                foreach (ObjectMethod constructor in constructors.Keys)
                {
                    IBurcatObject?[] candidateParameters = parameters;
                    ActionResult result = constructor.TryDirectInvoke(null, candidateParameters, ApplyCandidate);
                    if (result.SuccessfulExecution) { AfterConstructing?.Invoke(null, new(objectType, constructedParameters, (ConstructorInfo)constructor.Method, result.Value)); return result.Value; }
                }

                foreach (ObjectMethod constructor in constructors.Keys)
                {
                    ActionResult result = constructor.TryInvoke(null, parameters, out IEnumerable<string> _, ApplyCandidate);
                    if (result.SuccessfulExecution) { AfterConstructing?.Invoke(null, new(objectType, constructedParameters, (ConstructorInfo)constructor.Method, result.Value)); return result.Value; }
                }

                AfterConstructing?.Invoke(null, new(objectType, parameters, null, null));
                throw new InvalidOperationException($"There's no constructors avaliable in {objectType.Name} for the provided parameters.");
            }
            else
            {
                AfterConstructing?.Invoke(null, new(objectType, parameters, null, null));
                throw new InvalidOperationException($"There's no constructors avaliable in {objectType.Name}.");
            }
        }
        public static event EventHandler<BeforeConstructingEventArgs>? BeforeConstructing;
        /// <summary>Raised for each constructor candidate after parameter matching and before invocation.</summary>
        public static event EventHandler<AtConstructingEventArgs>? AtConstructing;
        public static event EventHandler<AfterConstructingEventArgs>? AfterConstructing;

        private static IBurcatObject?[]? ApplyConstructor(ObjectMethod candidate, IBurcatObject? target, IBurcatObject?[] parameters)
        {
            ConstructorInfo constructor = (ConstructorInfo)candidate.Method;
            AtConstructingEventArgs args = new(candidate.DeclaringType, parameters, constructor);
            AtConstructing?.Invoke(null, args);
            if (args.CalledConstructor is null) return null;
            if (args.CalledConstructor != constructor) throw new InvalidOperationException("A constructor event may reject a candidate but cannot replace it.");
            return args.Parameters ?? throw new InvalidOperationException("Constructor parameters cannot be null.");
        }

        /// <summary>
        /// Executes a cached method or action on a Burcat object type.
        /// </summary>
        /// <remarks>Validation attributes declared on the method validate its target object before invocation.</remarks>
        /// <param name="objectType">The type that owns or exposes the action.</param>
        /// <param name="objectBDP">The target object, or <see langword="null"/> for static actions.</param>
        /// <param name="name">The action name.</param>
        /// <param name="parameters">The protocol action parameters.</param>
        /// <returns>The action result or the protocol exception produced while trying to execute it.</returns>
        public static ActionResult ExecuteAction(Type objectType, IBurcatObject? objectBDP, string name, IBurcatObject?[] parameters)
        {
            BeforeExecutingActionEventArgs eventArgs = new(objectType, objectBDP, name, parameters);
            BeforeExecutingAction?.Invoke(null, eventArgs);
            parameters = eventArgs.Parameters;

            IBurcatObject?[] eventParameters = parameters;

            LinkedList<Type> genericTypesList = [];
            for (int i = 0; i < parameters.Length && parameters[i] is BurcatType type; i++) genericTypesList.AddLast(type.Nullable ? type.GetTypeCLR().MakeGenericType() : type.GetTypeCLR());
            Type[] genericTypes = [.. genericTypesList];

            MethodKey key = new(GuidList.FromType(objectType), genericTypes.Length == 0 ? GuidList.Empty : GuidList.FromTypes(genericTypes), name);
            if (genericTypes.Length != 0)
            {
                IBurcatObject?[] tmp = parameters;
                parameters = new IBurcatObject?[tmp.Length - genericTypes.Length];
                Array.Copy(tmp, genericTypes.Length, parameters, 0, parameters.Length);

                GenericMethod same = new(name, parameters.Length);
                ConcurrentDictionary<ObjectMethod, byte> methodsDictionary = Methods.GetOrAdd(key, []);
                if (GenericMethods[key.ClassGuid].Keys.FirstOrDefault(k => k.CompareTo(same) == 0) is GenericMethod method) methodsDictionary.TryAdd(new(genericTypes, method.Method), 0);
            }

            BurcatList<string> failedMessages = [];
            IBurcatObject?[]? ApplyCandidate(ObjectMethod candidate, IBurcatObject? target, IBurcatObject?[] values)
            {
                IBurcatObject?[]? edited = ApplyAction(candidate, target, values);
                if (edited is not null) eventParameters = [.. eventArgs.Parameters.Take(genericTypes.Length), .. edited];
                return edited;
            }
            if (Methods.TryGetValue(key, out ConcurrentDictionary<ObjectMethod, byte>? methods))
            {
                foreach (ObjectMethod method in methods.Keys)
                {
                    LinkedList<ValidationResult> validations = [];
                    ActionResult result = method.TryDirectInvoke(objectBDP, parameters, ApplyCandidate);
                    if (result.Exception is not null) return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, (MethodInfo)method.Method, result);
                    else if (result.SuccessfulExecution)
                        if (Validator.TryValidateValue(result.Value, new ValidationContext(result.Value ?? NothingInstance.Instance), validations, method.ObjectValidations)) return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, (MethodInfo)method.Method, result);
                       else return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, (MethodInfo)method.Method, ActionResult.Thrown(new($"Validation failed at method with name {name} in {objectType.Name}.", innerException: new BurcatException(validations.First!.Value.ErrorMessage ?? "No validation error message provided."))));
                }

                foreach (ObjectMethod method in methods.Keys)
                {
                    LinkedList<ValidationResult> validations = [];
                    ActionResult result = method.TryInvoke(objectBDP, parameters, out IEnumerable<string> failedValidations, ApplyCandidate);
                    if (result.Exception is not null) return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, (MethodInfo)method.Method, result);
                    else if (result.SuccessfulExecution)
                        if (Validator.TryValidateValue(result.Value, new ValidationContext(result.Value ?? NothingInstance.Instance), validations, method.ObjectValidations)) return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, (MethodInfo)method.Method, result);
                        else return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, (MethodInfo)method.Method, ActionResult.Thrown(new($"Validation failed at method with name {name} in {objectType.Name}.", innerException: new BurcatException(validations.First!.Value.ErrorMessage ?? "No validation error message provided."))));
                    else foreach (string validation in failedValidations) failedMessages.Add(validation);
                }

                return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, null, ActionResult.Thrown(new BurcatValidationException($"Method with name {name} in {objectType.Name} was found in cache, but none was executable with the provided parameters.", payload: failedMessages)));
            }
            else return RaiseAfterExecutingAction(objectType, objectBDP, name, eventParameters, null, ActionResult.Thrown(new NotInBurcatCacheException($"Method with name {name} in {objectType.Name} is not cached.")));
        }
        public static event EventHandler<BeforeExecutingActionEventArgs>? BeforeExecutingAction;
        /// <summary>Raised for each action candidate after parameter matching and before invocation.</summary>
        public static event EventHandler<AtExecutingActionEventArgs>? AtExecutingAction;
        public static event EventHandler<AfterExecutingActionEventArgs>? AfterExecutingAction;

        private static IBurcatObject?[]? ApplyAction(ObjectMethod candidate, IBurcatObject? target, IBurcatObject?[] parameters)
        {
            MethodInfo action = (MethodInfo)candidate.Method;
            AtExecutingActionEventArgs args = new(candidate.DeclaringType, target, action.Name, parameters, action);
            AtExecutingAction?.Invoke(null, args);
            if (args.CalledAction is null) return null;
            if (args.CalledAction != action) throw new InvalidOperationException("An action event may reject a candidate but cannot replace it.");
            return args.Parameters ?? throw new InvalidOperationException("Action parameters cannot be null.");
        }

        private static ActionResult RaiseAfterExecutingAction(Type objectType, IBurcatObject? objectBDP, string name, IBurcatObject?[] parameters, MethodInfo? info, ActionResult result)
        {
            AfterExecutingAction?.Invoke(null, new(objectType, objectBDP, name, parameters, info, result));
            return result;
        }

        /// <summary>
        /// Validates the cached field values and object-level state of a Burcat object.
        /// </summary>
        /// <param name="objectBDP">The object to validate.</param>
        /// <returns><see langword="null"/> when the state is valid; otherwise, the validation exception.</returns>
        public static BurcatException? ValidateState(IBurcatObject objectBDP)
        {
            Type objectType = objectBDP.GetType();
            LinkedList<ValidationResult> validations = [];

            foreach (ObjectField field in Fields[GuidList.FromType(objectType)].Keys)
                if (field.GetFunction is Func<object?, object?> function)
                {
                    object? value = function(objectBDP);
                    if (!Validator.TryValidateValue(value, new ValidationContext(value ?? NothingInstance.Instance) { MemberName = field.PublicName }, validations, field.Validations))
                        return new BurcatValidationException($"Validation failed at field with name {field.PublicName}.", innerException: new BurcatException(validations.First!.Value.ErrorMessage ?? "No validation error message provided."));
                }

            if (Constructors.TryGetValue(GuidList.FromType(objectType), out ConcurrentDictionary<ObjectMethod, byte>? constructors) && constructors.Keys.FirstOrDefault() is ObjectMethod method)
                if (!Validator.TryValidateValue(objectBDP, new ValidationContext(objectBDP ?? NothingInstance.Instance), validations, method.ObjectValidations))
                    return new BurcatValidationException($"General validation state of object failed.", innerException: new BurcatException(validations.First!.Value.ErrorMessage ?? "No validation error message provided."));

            return null;
        }

        /// <summary>
        /// Represents a cached field or property with compiled get and set delegates.
        /// </summary>
        private class ObjectField : IComparable<ObjectField>
        {
            private static Func<object?, object?> CreateGetter(FieldInfo info, bool isStatic)
            {
                var target = Expression.Parameter(typeof(object), "target");
                var castTarget = Expression.Convert(target, info.DeclaringType!);
                var fieldAccess = Expression.Field(isStatic ? null : castTarget, info);
                var castResult = Expression.Convert(fieldAccess, typeof(object));
                return Expression.Lambda<Func<object?, object?>>(castResult, target).Compile();
            }
            private static Func<object?, object?> CreateGetter(PropertyInfo info, bool isStatic)
            {
                var target = Expression.Parameter(typeof(object), "target");
                var castTarget = Expression.Convert(target, info.DeclaringType!);
                var propertyAccess = Expression.Property(isStatic ? null : castTarget, info);
                var castResult = Expression.Convert(propertyAccess, typeof(object));
                return Expression.Lambda<Func<object?, object?>>(castResult, target).Compile();
            }

            public static Action<object?, object?> CreateSetter(FieldInfo info, bool isStatic)
            {
                var targetParam = Expression.Parameter(typeof(object), "target");
                var valueParam = Expression.Parameter(typeof(object), "value");
                var convertMethod = typeof(Transformable).GetMethod(nameof(Transformable.DynamicCast), [typeof(object), typeof(FieldInfo)])!;
                var convertedValue = Expression.Convert(Expression.Call(convertMethod, valueParam, Expression.Constant(info)), info.FieldType);
                var fieldAccess = Expression.Field(isStatic ? null : Expression.Convert(targetParam, info.DeclaringType!), info);
                return Expression.Lambda<Action<object?, object?>>(Expression.Assign(fieldAccess, convertedValue), targetParam, valueParam).Compile();
            }
            private static Action<object?, object?> CreateSetter(PropertyInfo info, bool isStatic)
            {
                var targetParam = Expression.Parameter(typeof(object), "target");
                var valueParam = Expression.Parameter(typeof(object), "value");
                var convertMethod = typeof(Transformable).GetMethod(nameof(Transformable.DynamicCast), [typeof(object), typeof(PropertyInfo)])!;
                var convertedValue = Expression.Convert(Expression.Call(convertMethod, valueParam, Expression.Constant(info)), info.PropertyType);
                var propertyAccess = Expression.Property(isStatic ? null : Expression.Convert(targetParam, info.DeclaringType!), info);
                return Expression.Lambda<Action<object?, object?>>(Expression.Assign(propertyAccess, convertedValue), targetParam, valueParam).Compile();
            }

            private Type DeclaringType { get; }
            private string Key { get; }

            public Type FieldType { get; }
            public string PublicName { get; }
            public bool CanBeNull { get; }
            public bool IsStatic { get; }

            public MemberInfo? Member { get; }
            public Func<object?, object?>? GetFunction { get; private set; }
            public Action<object?, object?>? SetAction { get; private set; }

            public IEnumerable<ValidationAttribute> Validations { get; private set; }

            public ObjectField(Type declaringType, BurcatField field)
            {
                DeclaringType = declaringType;
                Key = field.Name.ToLower().Replace("_", null);

                FieldType = typeof(object);
                PublicName = field.Name;

                Validations = [];
            }
            public ObjectField(FieldInfo info)
            {
                DeclaringType = info.DeclaringType!;
                Key = info.Name.ToLower().Replace("_", null);

                FieldType = info.FieldType;
                PublicName = info.Name;
                CanBeNull = info.CanBeNull();
                IsStatic = info.IsStatic;

                Member = info;
                GetFunction = CreateGetter(info, IsStatic);
                SetAction = CreateSetter(info, IsStatic);

                Validations = [.. info.GetCustomAttributes<ValidationAttribute>()];
            }
            public ObjectField(PropertyInfo info)
            {
                DeclaringType = info.DeclaringType!;
                Key = info.Name.ToLower().Replace("_", null);

                FieldType = info.PropertyType;
                PublicName = info.Name;
                CanBeNull = info.CanBeNull();
                IsStatic = (info.GetGetMethod()?.IsStatic ?? false) || (info.GetSetMethod()?.IsStatic ?? false);

                Member = info;
                if (info.CanRead) GetFunction = CreateGetter(info, IsStatic);
                if (info.CanWrite) SetAction = CreateSetter(info, IsStatic);

                Validations = [.. info.GetCustomAttributes<ValidationAttribute>()];
            }

            public override bool Equals(object? obj)
            {
                if (obj is null) return false;
                else if (ReferenceEquals(this, obj)) return true;
                else if (obj is ObjectField objectField) return CompareTo(objectField) == 0;
                else return false;
            }
            public override int GetHashCode() => HashCode.Combine(Key);

            public int CompareTo(ObjectField? other)
            {
                if (other is null) return 1;
                else if (ReferenceEquals(this, other)) return 0;
                else
                {
                    int keyComparation = Key.CompareTo(other.Key);
                    if (keyComparation == 0 && DeclaringType != other.DeclaringType && DeclaringType.IsAssignableFrom(other.DeclaringType))
                    {
                        if (other.GetFunction is not null) GetFunction = other.GetFunction;
                        if (other.SetAction is not null) SetAction = other.SetAction;

                        Validations = Validations.Concat(other.Validations);

                        return 0;
                    }
                    else return keyComparation;
                }
            }
        }

        /// <summary>
        /// Represents an open generic method cached by name and parameter count.
        /// </summary>
        private class GenericMethod : IComparable<GenericMethod>
        {
            private string Key { get; }
            private int ParameterCount { get; }

            public MethodInfo Method { get; }

            public GenericMethod(string name, int parameterCount) { Key = name.ToLower().Replace("_", null); ParameterCount = parameterCount; Method = null!; }
            public GenericMethod(MethodInfo info)
            {
                Key = info.Name.ToLower().Replace("_", null);
                ParameterCount = info.GetParameters().Length;

                Method = info;
            }

            public override bool Equals(object? obj)
            {
                if (obj is null) return false;
                else if (ReferenceEquals(this, obj)) return true;
                else if (obj is GenericMethod genericMethod) return CompareTo(genericMethod) == 0;
                else return false;
            }
            public override int GetHashCode() => HashCode.Combine(Key, ParameterCount);


            public int CompareTo(GenericMethod? other)
            {
                if (other is null) return 0;
                else if (ReferenceEquals(this, other)) return 0;
                else
                {
                    int nameComparation = Key.CompareTo(other.Key);
                    if (nameComparation == 0) return ParameterCount.CompareTo(other.ParameterCount);
                    else return nameComparation;
                }
            }
        }

        /// <summary>
        /// Represents a cached constructor or method with compiled invocation delegates and validation metadata.
        /// </summary>
        private class ObjectMethod : IEquatable<ObjectMethod>
        {
            private static Func<object?[], object?> CreateConstructor(ConstructorInfo info)
            {
                var paramsInfo = info.GetParameters();
                var argsParam = Expression.Parameter(typeof(object[]), "args");
                var arguments = new Expression[paramsInfo.Length];
                for (int i = 0; i < paramsInfo.Length; i++) arguments[i] = Expression.Convert(Expression.ArrayIndex(argsParam, Expression.Constant(i)), paramsInfo[i].ParameterType);
                return Expression.Lambda<Func<object?[], object?>>(Expression.Convert(Expression.New(info, arguments), typeof(object)), argsParam).Compile();
            }

            private static Func<object?[], object?> CreateStaticMethod(MethodInfo info)
            {
                var paramsInfo = info.GetParameters();
                var argsParam = Expression.Parameter(typeof(object[]), "args");
                var arguments = new Expression[paramsInfo.Length];
                for (int i = 0; i < paramsInfo.Length; i++) arguments[i] = Expression.Convert(Expression.ArrayIndex(argsParam, Expression.Constant(i)), paramsInfo[i].ParameterType);

                var call = Expression.Call(info, arguments);
                Expression body = info.ReturnType == typeof(void) ? Expression.Block(call, Expression.Constant(null)) : Expression.Convert(call, typeof(object));
                return Expression.Lambda<Func<object?[], object>>(body, argsParam).Compile();
            }

            public static Func<object, object?[], object?> CreateInstanceMethod(MethodInfo info)
            {
                var paramsInfo = info.GetParameters();
                var targetParam = Expression.Parameter(typeof(object), "target");
                var argsParam = Expression.Parameter(typeof(object[]), "args");
                var instanceCast = Expression.Convert(targetParam, info.DeclaringType!);
                var arguments = new Expression[paramsInfo.Length];
                for (int i = 0; i < paramsInfo.Length; i++) arguments[i] = Expression.Convert(Expression.ArrayIndex(argsParam, Expression.Constant(i)), paramsInfo[i].ParameterType);

                var call = Expression.Call(instanceCast, info, arguments);
                Expression body = info.ReturnType == typeof(void) ? Expression.Block(call, Expression.Constant(null)) : Expression.Convert(call, typeof(object));
                return Expression.Lambda<Func<object, object?[], object?>>(body, targetParam, argsParam).Compile();
            }

            private List<ParameterInfo> Parameters { get; } = [];

            public Type DeclaringType { get; private set; }
            public MethodBase Method { get; private set; }
            public Func<object?[], object?>? StaticDelegate { get; private set; }
            public Func<object, object?[], object?>? InstanceDelegate { get; private set; }

            private SortedDictionary<int, List<ValidationAttribute>> ParameterValidations { get; set; } = [];
            public IEnumerable<ValidationAttribute> ObjectValidations { get; private set; }
            private ValidationAttribute[] ActionValidations { get; set; } = [];

            public ObjectMethod(ConstructorInfo info)
            {
                int i = 0;
                foreach (ParameterInfo parameter in info.GetParameters())
                {
                    Parameters.Add(parameter);
                    ParameterValidations.Add(i, []);
                    foreach (ValidationAttribute validator in parameter.GetCustomAttributes<ValidationAttribute>()) ParameterValidations[i].Add(validator);
                    i++;
                }

                DeclaringType = info.DeclaringType!;
                Method = info;
                StaticDelegate = CreateConstructor(info);

                ObjectValidations = [.. DeclaringType.GetCustomAttributes<ValidationAttribute>()];
            }
            public ObjectMethod(Type[] methodGenericTypes, MethodInfo info)
            {
                if (methodGenericTypes.Length > 0) info = info.MakeGenericMethod(methodGenericTypes);

                int i = 0;
                List<Type> types = [];
                foreach (ParameterInfo parameter in info.GetParameters())
                {
                    types.Add(parameter.ParameterType);

                    Parameters.Add(parameter);
                    ParameterValidations.Add(i, []);
                    foreach (BurcatCustomValidationAttribute validator in parameter.GetCustomAttributes<BurcatCustomValidationAttribute>()) ParameterValidations[i].Add(validator);
                    i++;
                }
                if (info.ReturnType != typeof(void)) types.Add(info.ReturnType);

                DeclaringType = info.DeclaringType!;
                Method = info;

                if (info.IsStatic) StaticDelegate = CreateStaticMethod(info);
                else InstanceDelegate = CreateInstanceMethod(info);

                ObjectValidations = [];//[.. DeclaringType.GetCustomAttributes<ValidationAttribute>()];
                ActionValidations = [.. info.GetCustomAttributes<ValidationAttribute>()];
            }

            public override bool Equals(object? objectBDP)
            {
                if (objectBDP is ObjectMethod method) return Equals(method);
                else return base.Equals(objectBDP);
            }
            public bool Equals(ObjectMethod? other)
            {
                if (other is null) return false;
                else if (ReferenceEquals(this, other)) return true;
                else if (Parameters.Count == other.Parameters.Count)
                {
                    for (int i = 0; i < Parameters.Count; i++)
                        if (Parameters[i].ParameterType != other.Parameters[i].ParameterType)
                            return false;

                    if (DeclaringType != other.DeclaringType && DeclaringType.IsAssignableFrom(other.DeclaringType))
                    {
                        if (other.StaticDelegate is not null) StaticDelegate = other.StaticDelegate;
                        if (other.InstanceDelegate is not null) InstanceDelegate = other.InstanceDelegate;
                        DeclaringType = other.DeclaringType;
                        Method = other.Method;
                        ActionValidations = other.ActionValidations;
                    }

                    return true;
                }
                else return false;
            }

            public override int GetHashCode()
            {
                HashCode hash = new();
                foreach (ParameterInfo parameter in Parameters) hash.Add(parameter.ParameterType);
                return hash.ToHashCode();
            }

            public ActionResult TryDirectInvoke(IBurcatObject? target, IBurcatObject?[] parameters, Func<ObjectMethod, IBurcatObject?, IBurcatObject?[], IBurcatObject?[]?>? before = null)
            {
                if (Parameters.Count == parameters.Length)
                {
                    object?[] values = new object?[parameters.Length];
                    bool invokable = true;

                    for (int i = 0; i < parameters.Length && invokable; i++)
                        if (parameters[i] is null && Parameters[i].CanBeNull()) values[i] = null;
                        else if (parameters[i] is object pValue)
                        {
                            if (Parameters[i].ParameterType.IsAssignableFrom(pValue.GetType())) values[i] = parameters[i];
                            else if (parameters[i] is BurcatTranslation translation && BurcatTranslator.TryTranslate(translation, out object? translationValue) && Parameters[i].ParameterType.IsAssignableFrom(translationValue.GetType())) values[i] = translationValue;
                            else invokable = false;
                        }
                        else invokable = false;

                    if (invokable)
                    {
                        if (before is not null)
                        {
                            IBurcatObject?[]? edited = before(this, target, parameters);
                            return edited is null ? ActionResult.Unsuccessful : TryDirectInvoke(target, edited);
                        }
                        foreach (KeyValuePair<int, List<ValidationAttribute>> kvp in ParameterValidations)
                            if (!Validator.TryValidateValue(values[kvp.Key], new ValidationContext(values[kvp.Key] ?? NothingInstance.Instance), null, kvp.Value))
                                return ActionResult.Unsuccessful;

                        if (ValidateActionTarget(target) is BurcatValidationException exception) return ActionResult.Thrown(exception);
                        else
                        {
                            object? result = target is null ? StaticDelegate!(values) : InstanceDelegate!(target, values);
                            if (result is object obj) return new(BurcatTranslator.ObjectTranslate(obj));
                            else return new();
                        }
                    }
                    else return ActionResult.Unsuccessful;
                }
                else return ActionResult.Unsuccessful;
            }

            private BurcatValidationException? ValidateActionTarget(IBurcatObject? target)
            {
                if (ActionValidations.Length == 0) return null;

                List<ValidationResult> validations = [];
                return Validator.TryValidateValue(target, new ValidationContext(target ?? NothingInstance.Instance), validations, ActionValidations)
                    ? null : new BurcatValidationException($"Validation failed before action {Method.Name} in {DeclaringType.Name}.", innerException: new BurcatException(validations[0].ErrorMessage ?? "No validation error message provided."));
            }

            public ActionResult TryInvoke(IBurcatObject? target, IBurcatObject?[] parameters, out IEnumerable<string> validations, Func<ObjectMethod, IBurcatObject?, IBurcatObject?[], IBurcatObject?[]?>? before = null)
            {
                validations = [];
                if (Parameters.Count == parameters.Length)
                {
                    object?[] values = new object?[parameters.Length];
                    bool invokable = true;

                    for (int i = 0; i < parameters.Length && invokable; i++)
                    if (Transformable.TryDynamicCast(parameters[i], Parameters[i], out object? value)) values[i] = value;
                    else if (parameters[i] is BurcatTranslation translation && BurcatTranslator.TryTranslate(translation, out value) && Transformable.TryDynamicCast(value, Parameters[i], out value)) values[i] = value;
                    else invokable = false;

                    LinkedList<ValidationResult> failedValidations = [];
                    if (invokable)
                    {
                        if (before is not null)
                        {
                            IBurcatObject?[]? edited = before(this, target, parameters);
                            return edited is null ? ActionResult.Unsuccessful : TryInvoke(target, edited, out validations);
                        }
                        foreach (KeyValuePair<int, List<ValidationAttribute>> kvp in ParameterValidations)
                            if (!Validator.TryValidateValue(values[kvp.Key], new ValidationContext(values[kvp.Key] ?? NothingInstance.Instance), failedValidations, kvp.Value))
                            { validations = failedValidations.Where(v => v.ErrorMessage is not null).Select(v => v.ErrorMessage!); return ActionResult.Unsuccessful; }

                        if (ValidateActionTarget(target) is BurcatValidationException exception) return ActionResult.Thrown(exception);
                        else
                        {
                            object? result = target is null ? StaticDelegate!(values) : InstanceDelegate!(target, values);
                            if (result is object obj) return new(BurcatTranslator.ObjectTranslate(obj));
                            else return new();
                        }
                    }
                    else return ActionResult.Unsuccessful;
                }
                else return ActionResult.Unsuccessful;
            }
        }

        /// <summary>
        /// Identifies a cached method group by declaring type, generic type arguments, and action name.
        /// </summary>
        private class MethodKey : IComparable<MethodKey>
        {
            public GuidList ClassGuid { get; }
            public GuidList MethodGuid { get; }
            public string Name { get; }

            public MethodKey(GuidList classGuid, GuidList methodGuid, string name) { ClassGuid = classGuid; Name = name.ToLower().Replace("_", null); MethodGuid = methodGuid; }
            public MethodKey(GuidList classGuid, GuidList methodGuid, MethodInfo info) : this(classGuid, methodGuid, info.Name) { }
            public MethodKey(GuidList classGuid, MethodInfo info) : this(classGuid, GuidList.Empty, info.Name) { }
            public MethodKey(GuidList classGuid, string name) : this(classGuid, GuidList.Empty, name) { }

            public override bool Equals(object? obj)
            {
                if (obj is null) return false;
                else if (ReferenceEquals(this, obj)) return true;
                else if (obj is MethodKey methodKey) return CompareTo(methodKey) == 0;
                else return false;
            }
            public override int GetHashCode() => HashCode.Combine(ClassGuid, MethodGuid, Name);

            public int CompareTo(MethodKey? other)
            {
                if (other is null) return 1;
                else if (ReferenceEquals(this, other)) return 0;
                else
                {
                    int classComparation = ClassGuid.CompareTo(other.ClassGuid);
                    if (classComparation == 0)
                    {
                        int methodComparation = MethodGuid.CompareTo(other.MethodGuid);
                        if (methodComparation == 0) return Name.CompareTo(other.Name);
                        else return methodComparation;
                    }
                    else return classComparation;
                }
            }
        }
    }
}
