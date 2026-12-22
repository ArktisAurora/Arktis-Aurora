using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.UI.Containers;

namespace ArctisAurora.Core.UI
{
    // One item a container's list shows.
    public interface IListItem
    {
        // What tells it apart from the list's other items, the same from one Fill to the next.
        object Key { get; }
    }

    // What a container's items look like, until its first Fill says what an item is.
    public class ItemList
    {
        internal ItemTemplate[] templates = Array.Empty<ItemTemplate>();

        // what a new item's written sizes are multiplied by
        internal float scale = 1f;

        internal ItemList() { }

        // The item whose controls hold control.
        public static bool TryItem<T>(Control? control, out T item) where T : struct, IListItem
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c.parent is ContainerControl container && container.items is ItemList<T> list && list.TryItemOf(c, out item)) return true;

            item = default;
            return false;
        }
    }

    // A container's items and the controls built for them.
    internal sealed class ItemList<T> : ItemList where T : struct, IListItem
    {
        private struct Slot
        {
            public T item;
            public object key;
            public Control root;
            public int template;
            public bool kept;
        }

        private readonly ContainerControl container;

        // by template: what fills its controls and which items it takes
        private readonly ItemWrite<T>[] writes;
        private readonly ItemTest<T>?[] tests;
        private readonly int stride;

        // the items shown, by index and by key, with stride bound controls each
        private Slot[] slots = Array.Empty<Slot>();
        private Control[] bound = Array.Empty<Control>();
        private Dictionary<object, int> indexOf = new Dictionary<object, int>();
        private int count;

        // the same for the items being filled in
        private Slot[] nextSlots = Array.Empty<Slot>();
        private Control[] nextBound = Array.Empty<Control>();
        private Dictionary<object, int> nextIndexOf = new Dictionary<object, int>();

        // the controls that stay, while the container's children are put in order
        private readonly HashSet<Entity> staying = new HashSet<Entity>();
        private readonly Predicate<Entity> isStaying;

        internal ItemList(ContainerControl container, ItemList written)
        {
            this.container = container;
            templates = written.templates;
            scale = written.scale;
            isStaying = staying.Contains;

            writes = new ItemWrite<T>[templates.Length];
            tests = new ItemTest<T>?[templates.Length];
            for (int i = 0; i < templates.Length; i++)
            {
                writes[i] = templates[i].Writer<T>(container.name);
                tests[i] = templates[i].Test<T>(container.name);
                stride = Math.Max(stride, templates[i].BoundCount);
            }
        }

        // Shows the items in their order: one already shown keeps its controls, and one left out loses them.
        internal void Fill(ReadOnlySpan<T> items)
        {
            if (nextSlots.Length < items.Length)
            {
                nextSlots = new Slot[items.Length];
                nextBound = new Control[items.Length * stride];
            }
            nextIndexOf.Clear();
            for (int i = 0; i < items.Length; i++)
            {
                ref Slot slot = ref nextSlots[i];
                slot.key = items[i].Key;
                nextIndexOf.Add(slot.key, i);
                slot.template = TemplateFor(in items[i]);
            }

            bool hasChanged = items.Length != count;
            for (int i = 0; i < items.Length; i++)
            {
                ref Slot slot = ref nextSlots[i];
                slot.item = items[i];
                if (indexOf.TryGetValue(slot.key, out int was) && slots[was].template == slot.template && IsHeld(slots[was].root))
                {
                    slots[was].kept = true;
                    slot.root = slots[was].root;
                    bound.AsSpan(was * stride, stride).CopyTo(nextBound.AsSpan(i * stride));
                    hasChanged |= was != i;
                }
                else
                {
                    slot.root = templates[slot.template].Build(nextBound, i * stride);
                    if (scale != 1f) slot.root.ScaleBy(scale);
                    hasChanged = true;
                }
                writes[slot.template](nextBound, i * stride, in items[i]);
            }

            if (hasChanged) Place(items.Length);

            Array.Clear(slots, 0, count);
            Array.Clear(bound, 0, count * stride);
            (slots, nextSlots) = (nextSlots, slots);
            (bound, nextBound) = (nextBound, bound);
            (indexOf, nextIndexOf) = (nextIndexOf, indexOf);
            count = items.Length;
        }

        // Destroys what is left out and puts the items in order after the container's other children.
        private void Place(int length)
        {
            staying.Clear();
            for (int i = 0; i < count; i++)
            {
                if (slots[i].kept) staying.Add(slots[i].root);
                else if (IsHeld(slots[i].root)) slots[i].root.Destroy();
            }

            List<Entity> children = container.children;
            children.RemoveAll(isStaying);
            for (int i = 0; i < length; i++)
            {
                Control root = nextSlots[i].root;
                if (IsHeld(root)) children.Add(root);
                else container.AddChild(root);
            }
            container.Pool.MarkOrderDirty();
            container.InvalidateLayout();
        }

        internal bool TryItemOf(Control root, out T item)
        {
            for (int i = 0; i < count; i++)
            {
                if (!ReferenceEquals(slots[i].root, root)) continue;

                item = slots[i].item;
                return true;
            }
            item = default;
            return false;
        }

        // The first template that takes the item.
        private int TemplateFor(in T item)
        {
            ItemTest<T>?[] tests = this.tests;
            for (int i = 0; i < tests.Length; i++)
                if (tests[i] is not ItemTest<T> takes || takes(in item)) return i;

            throw new Exception($"No <Template> in '{container.name}' takes the {typeof(T).Name} '{item.Key}'.");
        }

        private bool IsHeld(Control root) => ReferenceEquals(root.parent, container);
    }
}
