using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using System.Linq.Expressions;
using System.Reflection;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI
{
    // Fills the bound controls of one built item, which start at first.
    internal delegate void ItemWrite<T>(Control[] bound, int first, in T item);

    // Whether a template takes an item.
    internal delegate bool ItemTest<T>(in T item);

    // What one item of a container's list looks like, read from its <Template> once and compiled.
    [A_XSDType("Template", "UI")]
    public sealed class ItemTemplate
    {
        // One attribute an item fills: the bound control it is on and the item's member it takes.
        private readonly struct Binding
        {
            public readonly int control;
            public readonly Type type;
            public readonly MemberInfo target;
            public readonly string source;

            public Binding(int control, Type type, MemberInfo target, string source)
            {
                this.control = control;
                this.type = type;
                this.target = target;
                this.source = source;
            }
        }

        // what the compiled steps are handed, and the calls they make
        private static readonly ParameterExpression bound = Expression.Parameter(typeof(Control[]));
        private static readonly ParameterExpression first = Expression.Parameter(typeof(int));
        private static readonly MethodInfo addChild = typeof(Entity).GetMethod(nameof(Entity.AddChild))!;
        private static readonly MethodInfo setTemplates = typeof(ContainerControl).GetMethod(nameof(ContainerControl.SetTemplates), BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly MethodInfo combine = typeof(Delegate).GetMethod(nameof(Delegate.Combine), new[] { typeof(Delegate), typeof(Delegate) })!;

        private readonly List<Binding> bindings = new List<Binding>(4);

        [A_XSDElementProperty("When", "UI", "The item's bool member that picks this template. Left out, it takes every item no template before it took.")]
        public string? When { get; }

        [A_XSDElementProperty("Like", "UI", "The Name of the container in this document whose templates this container shares. An empty Template, alone in its container.")]
        public string? Like { get; }

        // Makes one item, leaves its bound controls in the array from the index on, and returns its root.
        internal Func<Control[], int, Control> Build { get; }

        internal int BoundCount { get; private set; }

        // what it compiled for its item type, the same for every list it is in
        private Delegate? writer;
        private Delegate? tester;

        // a control's parts may hold templates, an item may not
        private readonly bool isParts;

        // The <Template>s directly inside a type's element, compiled on the first ask and kept on the element.
        internal static ItemTemplate[] Of(XElement element, Type type)
        {
            ItemTemplate[]? known = element.Annotation<ItemTemplate[]>();
            if (known != null) return known;

            if (!typeof(ContainerControl).IsAssignableFrom(type))
                throw new Exception($"{type.Name} cannot hold a <Template>; put it in a <StackPanel>, <WrapPanel> or <Container>.");
            if (type.GetMethod(nameof(ContainerControl.AddChild))!.DeclaringType != typeof(ContainerControl))
                throw new Exception($"{type.Name} places its own children, so it cannot hold a <Template>; put one in a <StackPanel>, <WrapPanel> or <Container>.");

            int count = 0;
            foreach (XElement child in element.Elements())
            {
                if (!IsTemplate(child)) continue;
                if ((string?)child.Attribute(nameof(Like)) is string named)
                {
                    ItemTemplate[] shared = Of(Named(element, named), type);
                    element.AddAnnotation(shared);
                    return shared;
                }
                count++;
            }

            ItemTemplate[] compiled = new ItemTemplate[count];
            int next = 0;
            foreach (XElement child in element.Elements())
                if (IsTemplate(child)) compiled[next++] = new ItemTemplate(child);
            element.AddAnnotation(compiled);
            return compiled;
        }

        private static bool IsTemplate(XElement element) => AnyXMLType.FindType(element.Name.LocalName) == typeof(ItemTemplate);

        // The element of this name in the document an element is in.
        private static XElement Named(XElement element, string name)
        {
            XElement root = element;
            while (root.Parent != null) root = root.Parent;
            foreach (XElement other in root.DescendantsAndSelf())
                if ((string?)other.Attribute("Name") == name) return other;

            throw new Exception($"<Template Like=\"{name}\"> names no element of its document.");
        }

        private ItemTemplate()
        {
            isParts = true;
            Build = null!;
        }

        internal ItemTemplate(XElement template)
        {
            When = (string?)template.Attribute(nameof(When));

            List<ParameterExpression> parts = new List<ParameterExpression>(8);
            List<Expression> steps = new List<Expression>(32);
            foreach (XElement root in template.Elements())
            {
                if (parts.Count > 0) throw new Exception("A <Template> holds one element, with everything else inside it.");
                Add(root, null, parts, steps);
            }
            if (parts.Count == 0) throw new Exception("A <Template> is empty.");

            steps.Add(parts[0]);
            Build = Expression.Lambda<Func<Control[], int, Control>>(Expression.Block(typeof(Control), parts, steps), bound, first).Compile(preferInterpretation: true);
        }

        #region ---- reading ----
        // What gives a new control of a type the attributes and children an element has.
        internal static Action<Control> PartsOf(XElement element, Type type)
        {
            ItemTemplate reader = new ItemTemplate();
            ParameterExpression control = Expression.Parameter(typeof(Control));
            ParameterExpression root = Expression.Variable(type);
            List<ParameterExpression> parts = new List<ParameterExpression>(8) { root };
            List<Expression> steps = new List<Expression>(32) { Expression.Assign(root, Expression.Convert(control, type)) };

            reader.SetAttributes(element, root, steps);
            reader.AddInside(element, root, parts, steps);
            if (reader.BoundCount > 0) throw new Exception($"Bind on a part of <{element.Name.LocalName}> is outside a <Template>.");

            return Expression.Lambda<Action<Control>>(Expression.Block(typeof(void), parts, steps), control).Compile(preferInterpretation: true);
        }

        // Adds the steps that make an element, put it in its owner and make what is inside it.
        private void Add(XElement element, ParameterExpression? owner, List<ParameterExpression> parts, List<Expression> steps)
        {
            Type type = AnyXMLType.FindType(element.Name.LocalName) ?? throw new Exception($"<{element.Name.LocalName}> in a <Template> is no known element.");
            if (type == typeof(ItemTemplate)) throw new Exception("A <Template> cannot hold another <Template>.");

            ParameterExpression part = Expression.Variable(type);
            parts.Add(part);
            steps.Add(Expression.Assign(part, Expression.New(type)));
            SetAttributes(element, part, steps);

            if (owner != null) steps.Add(Attach(owner, part));
            AddInside(element, part, parts, steps);
        }

        // Adds the steps that make an element's children and hand it its <Template>s.
        private void AddInside(XElement element, ParameterExpression owner, List<ParameterExpression> parts, List<Expression> steps)
        {
            bool hasTemplates = false;
            foreach (XElement child in element.Elements())
            {
                if (!isParts || !IsTemplate(child))
                {
                    Add(child, owner, parts, steps);
                    continue;
                }
                if (!hasTemplates) steps.Add(Expression.Call(owner, setTemplates, Expression.Constant(Of(element, owner.Type))));
                hasTemplates = true;
            }
        }

        private void SetAttributes(XElement element, ParameterExpression part, List<Expression> steps)
        {
            foreach (XAttribute attribute in element.Attributes())
            {
                if (string.Equals(attribute.Name.LocalName, nameof(Control.Bind), StringComparison.OrdinalIgnoreCase))
                {
                    Bind(attribute.Value, part, steps);
                    continue;
                }
                if (!Control.Resolve(part.Type, attribute, out MemberInfo member, out object value)) continue;

                MemberExpression target = Expression.MakeMemberAccess(part, member);
                Expression given = Expression.Constant(value);
                if (value is Delegate) given = Expression.Call(combine, target, given);
                steps.Add(Expression.Assign(target, Expression.Convert(given, target.Type)));
            }
        }

        private static Expression Attach(ParameterExpression owner, ParameterExpression part)
        {
            if (typeof(Control).IsAssignableFrom(part.Type)) return Expression.Call(owner, addChild, part);

            FieldInfo list = Control.ListFor(owner.Type, part.Type);
            return Expression.Call(Expression.Field(owner, list), list.FieldType.GetMethod("Add")!, part);
        }

        // Keeps the control for its items to fill, by "Attribute=member" pairs.
        private void Bind(string pairs, ParameterExpression part, List<Expression> steps)
        {
            steps.Add(Expression.Assign(Expression.ArrayAccess(bound, Expression.Add(first, Expression.Constant(BoundCount))), part));
            foreach (string pair in pairs.Split(',', StringSplitOptions.TrimEntries))
            {
                int equals = pair.IndexOf('=');
                if (equals < 1) throw new Exception($"Bind=\"{pairs}\" in a <Template> is not written as \"Attribute=member, Attribute=member\".");

                string attribute = pair[..equals].TrimEnd();
                MemberInfo target = Control.MemberFor(part.Type, attribute)
                    ?? throw new Exception($"Bind=\"{pairs}\" in a <Template>: {part.Type.Name} has no attribute '{attribute}'.");
                bindings.Add(new Binding(BoundCount, part.Type, target, pair[(equals + 1)..].TrimStart()));
            }
            BoundCount++;
        }
        #endregion

        #region ---- filling ----
        // What fills a built item from a T; an attribute already at its value is left alone.
        internal ItemWrite<T> Writer<T>(string list)
        {
            if (writer is ItemWrite<T> known) return known;

            ParameterExpression item = Expression.Parameter(typeof(T).MakeByRefType());
            Expression[] writes = new Expression[bindings.Count];
            for (int i = 0; i < writes.Length; i++)
            {
                Binding binding = bindings[i];
                Expression control = Expression.ArrayIndex(bound, Expression.Add(first, Expression.Constant(binding.control)));
                MemberExpression target = Expression.MakeMemberAccess(Expression.Convert(control, binding.type), binding.target);
                MemberExpression source = MemberOf<T>(item, binding.source, list);
                if (!target.Type.IsAssignableFrom(source.Type))
                    throw new Exception($"<Template> in '{list}' binds {typeof(T).Name}.{binding.source}, a {source.Type.Name}, to {binding.target.Name}, which takes a {target.Type.Name}.");

                Expression write = Expression.Assign(target, source);
                writes[i] = IsComparable(target.Type) ? Expression.IfThen(Expression.NotEqual(target, source), write) : write;
            }

            Expression body = writes.Length == 0 ? Expression.Empty() : Expression.Block(typeof(void), writes);
            ItemWrite<T> compiled = Expression.Lambda<ItemWrite<T>>(body, bound, first, item).Compile();
            writer = compiled;
            return compiled;
        }

        // What tells whether the template takes a T; null when it takes all of them.
        internal ItemTest<T>? Test<T>(string list)
        {
            if (When == null) return null;
            if (tester is ItemTest<T> known) return known;

            ParameterExpression item = Expression.Parameter(typeof(T).MakeByRefType());
            MemberExpression source = MemberOf<T>(item, When, list);
            if (source.Type != typeof(bool))
                throw new Exception($"<Template When=\"{When}\"> in '{list}': {typeof(T).Name}.{When} is a {source.Type.Name}, not a bool.");
            ItemTest<T> compiled = Expression.Lambda<ItemTest<T>>(source, item).Compile();
            tester = compiled;
            return compiled;
        }

        private static MemberExpression MemberOf<T>(ParameterExpression item, string name, string list)
        {
            foreach (MemberInfo member in typeof(T).GetMember(name, BindingFlags.Public | BindingFlags.Instance))
                if (member is FieldInfo || member is PropertyInfo) return Expression.MakeMemberAccess(item, member);

            throw new Exception($"<Template> in '{list}' names '{name}', which {typeof(T).Name} does not have.");
        }

        private static bool IsComparable(Type type) =>
            !type.IsValueType || type.IsPrimitive || type.IsEnum || type.GetMethod("op_Inequality") != null;
        #endregion
    }
}
