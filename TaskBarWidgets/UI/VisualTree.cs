using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TaskBarWidgets.UI;

internal static class VisualTree
{
    // Preorder, in XAML child order. Keep one traversal stack instead of a
    // chain of enumerators for every nested template on the page.
    internal static IEnumerable<DependencyObject> Walk(DependencyObject root, bool includeRoot = true)
    {
        if (includeRoot) yield return root;
        var pending = new Stack<(DependencyObject Parent, int Next)>();
        pending.Push((root, 0));
        while (pending.TryPop(out var entry))
        {
            if (entry.Next >= VisualTreeHelper.GetChildrenCount(entry.Parent)) continue;
            pending.Push((entry.Parent, entry.Next + 1));
            var child = VisualTreeHelper.GetChild(entry.Parent, entry.Next);
            yield return child;
            pending.Push((child, 0));
        }
    }
}
