using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Xml.Linq;

namespace ArctisAurora.Core.Filing.Serialization
{
    // Attribute-driven XML reflection, shared by every reader that maps engine XML onto types:
    //   - XML attribute  <-> scalar [A_XSDElementProperty] member
    //   - nested element <-> complex [A_XSDType] member, or an entry in a List<> child field
    public static class XmlReflection
    {
        private static readonly Diagnostics.LogChannel Log = Diagnostics.LogChannel.For("XML");

        // tolerant: a value that no longer converts is warned about and left alone, instead of throwing.
        public static void ApplyAttributes(XElement element, object node, bool tolerant = false)
        {
            Scalars known = scalarsOf.GetOrAdd(node.GetType(), createScalars);
            for (int i = 0; i < known.members.Length; i++)
            {
                XAttribute? attribute = AttributeNamed(element, known.names[i]);
                if (attribute == null) continue;

                MemberInfo member = known.members[i];
                Type memberType = MemberType(member);
                Type? domain = known.domains[i];
                Type parseType = domain ?? memberType;
                object value;
                try
                {
                    value = TypeDescriptor.GetConverter(parseType).ConvertFromInvariantString(attribute.Value);
                    if (domain != null) value = Enum.Parse(memberType, Enum.GetName(domain, value));
                }
                catch (Exception) when (tolerant)
                {
                    Log.Warn($"'{attribute.Value}' is not a valid {parseType.Name} for "
                        + $"{known.names[i]} on {node.GetType().Name} — keeping {GetMember(member, node)}.");
                    continue;
                }
                SetMember(member, node, value);
            }
        }

        private static XAttribute? AttributeNamed(XElement element, string name)
        {
            for (XAttribute? attribute = element.FirstAttribute; attribute != null; attribute = attribute.NextAttribute)
                if (string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) return attribute;

            return null;
        }

        // A type's scalar members, each with its XML attribute name and its domain.
        private sealed class Scalars
        {
            public readonly MemberInfo[] members;
            public readonly string[] names;
            public readonly Type?[] domains;

            public Scalars(Type type)
            {
                int count = 0;
                foreach (MemberInfo member in AnnotatedMembers(type))
                    if (IsScalarMember(MemberType(member))) count++;

                members = new MemberInfo[count];
                names = new string[count];
                domains = new Type?[count];
                int next = 0;
                foreach (MemberInfo member in AnnotatedMembers(type))
                {
                    if (!IsScalarMember(MemberType(member))) continue;
                    members[next] = member;
                    names[next] = member.GetCustomAttribute<A_XSDElementPropertyAttribute>()!.Name;
                    domains[next++] = A_XSDDomainAttribute.DomainOf(member);
                }
            }
        }

        // found on a type's first use, from any thread
        private static readonly ConcurrentDictionary<Type, Scalars> scalarsOf = new ConcurrentDictionary<Type, Scalars>();
        private static readonly Func<Type, Scalars> createScalars = type => new Scalars(type);

        private static IEnumerable<MemberInfo> AnnotatedMembers(Type type) =>
            type.GetMembers(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.GetCustomAttribute<A_XSDElementPropertyAttribute>() != null);

        // The same three-way split XSDGenerator makes. A collection is a repeated child element and a
        // complex [A_XSDType] is a single one; only what is left can be an XML attribute. Annotating
        // a List member used to land it here too, and it was written out as its own type name.
        private static bool IsComplexMember(Type type) =>
            !type.IsEnum && type.GetCustomAttribute<A_XSDTypeAttribute>(false) != null;

        private static bool IsListMember(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>);

        private static bool IsScalarMember(Type type) => !IsComplexMember(type) && !IsListMember(type);

        public static MemberInfo[] ScalarMembers(Type type) => scalarsOf.GetOrAdd(type, createScalars).members;

        private static readonly Dictionary<Type, Dictionary<MemberInfo, object>> defaultCache = new();

        // Every scalar's default, read off a throwaway instance and cached per type.
        public static Dictionary<MemberInfo, object> Defaults(Type type)
        {
            if (defaultCache.TryGetValue(type, out Dictionary<MemberInfo, object> cached))
                return cached;

            object probe = Activator.CreateInstance(type);
            Dictionary<MemberInfo, object> defaults = new();
            foreach (MemberInfo member in ScalarMembers(type))
                defaults[member] = GetMember(member, probe);

            (probe as Entity)?.Destroy();
            defaultCache[type] = defaults;
            return defaults;
        }

        public static IEnumerable<MemberInfo> ComplexMembers(Type type) =>
            AnnotatedMembers(type).Where(m => IsComplexMember(MemberType(m)));

        public static IEnumerable<FieldInfo> ChildListFields(Type type) =>
            type.GetFields(BindingFlags.Public | BindingFlags.Instance)
                .Where(f => f.FieldType.IsGenericType
                            && f.FieldType.GetGenericTypeDefinition() == typeof(List<>));

        public static Type MemberType(MemberInfo m) =>
            m is PropertyInfo p ? p.PropertyType : ((FieldInfo)m).FieldType;

        public static void SetMember(MemberInfo m, object target, object value)
        {
            if (m is PropertyInfo p) p.SetValue(target, value);
            else ((FieldInfo)m).SetValue(target, value);
        }

        public static object GetMember(MemberInfo m, object target) =>
            m is PropertyInfo p ? p.GetValue(target) : ((FieldInfo)m).GetValue(target);
    }
}
