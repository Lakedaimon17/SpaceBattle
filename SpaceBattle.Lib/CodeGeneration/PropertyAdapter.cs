using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SpaceBattle.Lib;

public abstract class PropertyAdapter
{
    private readonly IDictionary<string, object> _target;

    protected PropertyAdapter(IDictionary<string, object> target) => _target = target;

    protected T Read<T>(string key) => Ioc.Resolve<T>(key, _target);

    protected void Write<T>(string key, T value) => Ioc.Resolve<ICommand>(key, _target, value!).Execute();

    internal static Type Generate(Type ability, string prefix)
    {
        Validate(ability);
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SpaceBattle.Adapters"),
            AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule("Adapters").DefineType("Adapter",
            TypeAttributes.Public | TypeAttributes.Sealed, typeof(PropertyAdapter), [ability]);

        var parent = typeof(PropertyAdapter).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
            [typeof(IDictionary<string, object>)]).GetILGenerator();
        ctor.Emit(OpCodes.Ldarg_0);
        ctor.Emit(OpCodes.Ldarg_1);
        ctor.Emit(OpCodes.Call, parent);
        ctor.Emit(OpCodes.Ret);

        foreach (var property in ability.GetProperties())
        {
            var member = type.DefineProperty(property.Name, PropertyAttributes.None, property.PropertyType, null);
            if (property.GetMethod is { } get)
                member.SetGetMethod(Implement(get, property, false));
            if (property.SetMethod is { } set)
                member.SetSetMethod(Implement(set, property, true));
        }
        return type.CreateType();

        MethodBuilder Implement(MethodInfo method, PropertyInfo property, bool write)
        {
            var implementation = type.DefineMethod(method.Name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.SpecialName,
                method.ReturnType, method.GetParameters().Select(p => p.ParameterType).ToArray());
            var il = implementation.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, PropertyBindings.Key(prefix, property.Name, write));
            if (write) il.Emit(OpCodes.Ldarg_1);
            var operation = typeof(PropertyAdapter).GetMethod(write ? nameof(Write) : nameof(Read),
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            il.Emit(OpCodes.Call, operation.MakeGenericMethod(property.PropertyType));
            il.Emit(OpCodes.Ret);
            type.DefineMethodOverride(implementation, method);
            return implementation;
        }
    }

    internal static void Validate(Type ability)
    {
        if (!ability.IsInterface || !ability.IsVisible || ability.ContainsGenericParameters)
            throw new ArgumentException($"{ability} must be a public, closed interface.");
        if (ability.GetInterfaces().Length != 0)
            throw new ArgumentException($"{ability} inherits another interface.");

        var properties = ability.GetProperties();
        var accessors = properties.SelectMany(p => p.GetAccessors()).ToHashSet();
        if (properties.Length == 0 || ability.GetMethods().Except(accessors).Any())
            throw new ArgumentException($"{ability} must declare only properties, without methods or events.");

        foreach (var property in properties)
        {
            if (property.GetIndexParameters().Length != 0 || property.GetAccessors().Any(m => m.IsStatic) ||
                property.SetMethod?.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) == true ||
                property.PropertyType.IsByRefLike || !property.PropertyType.IsAssignableTo(typeof(object)))
                throw new ArgumentException($"{ability}.{property.Name} must be an ordinary instance property.");
        }
    }
}
