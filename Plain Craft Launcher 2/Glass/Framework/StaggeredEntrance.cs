// SPDX-License-Identifier: MPL-2.0
// Copyright (c) 2026 PCL Living Fork contributors.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCLLF.Wpf.Motion;

/// <summary>
/// 页面和列表会同时进场，缩短逐项延迟，避免前一帧耗时过长时整页一直等待。
/// </summary>
public static class StaggeredEntrance {
    public static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(160);
    public static readonly TimeSpan Step = TimeSpan.FromMilliseconds(12);
    public const int MaxSteps = 5;
    public const double StartScale = .99, Rise = 6;
    private const double MaxFrame = 1 / 12d;

    private static readonly List<Entry> Active = new();
    private static readonly Dictionary<UIElement, Entry> ByElement = new(ReferenceEqualityComparer.Instance);
    private static double _last = double.NaN;
    private static MotionFrameLimit _frameLimit;

    /// <summary>True while any entrance is still playing.</summary>
    public static bool IsPlaying => Active.Count > 0;

    internal static bool PinsBackdrop(UIElement element) =>
        IsPlaying && ByElement.TryGetValue(element, out var entry) && entry.PinsBackdrop;

    public static void Play(IEnumerable<UIElement> items) => Play(items, new Vector(0, Rise));

    internal static void Play(IEnumerable<UIElement> items, Vector offset, Predicate<UIElement>? cacheItem = null) {
        if (!MotionPreferences.AllowsAnimation) return;
        int index = 0;
        foreach (UIElement item in items) {
            if (item.Visibility != Visibility.Visible) continue;
            if (ByElement.Remove(item, out Entry? previous)) { previous.Restore(); Active.Remove(previous); }
            if (ScrollViewport.IsOutside(item)) continue;
            // Long lists only stagger the first screenful; later items enter with the last step.
            var entry = new Entry(item, Step.TotalSeconds * Math.Min(index, MaxSteps), offset, cacheItem?.Invoke(item) == true);
            Active.Add(entry); ByElement[item] = entry;
            index++;
        }
        if (Active.Count > 0 && double.IsNaN(_last)) {
            _last = double.NegativeInfinity; // first rendered frame sets the time origin
            _frameLimit = default;
            CompositionTarget.Rendering += OnFrame;
        }
    }

    /// <summary>The first panel under <paramref name="root"/> that lays out several visible items (cards, rows).</summary>
    public static Panel? FindItemsPanel(DependencyObject root, int maxDepth = 10) {
        var queue = new Queue<(DependencyObject Node, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0) {
            (DependencyObject node, int depth) = queue.Dequeue();
            if (node is Panel panel && panel.Children.OfType<UIElement>().Count(child => child.Visibility == Visibility.Visible) >= 2) return panel;
            if (depth >= maxDepth) continue;
            int count = node is Visual ? VisualTreeHelper.GetChildrenCount(node) : 0;
            for (int i = 0; i < count; i++) queue.Enqueue((VisualTreeHelper.GetChild(node, i), depth + 1));
        }
        return null;
    }

    private static void OnFrame(object? sender, EventArgs args) {
        if (!MotionPreferences.AllowsAnimation) {
            while (Active.Count > 0) Cancel(Active[^1]);
            return;
        }
        double now = (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;
        if (!_frameLimit.Advance(now)) return;
        double step = double.IsNegativeInfinity(_last) ? 0 :
            Math.Clamp(now - _last, 0, Math.Max(MaxFrame, MotionPreferences.FrameInterval)) * MotionPreferences.PlaybackRate;
        _last = now;
        for (int index = Active.Count - 1; index >= 0; index--) {
            Entry entry = Active[index];
            if (entry.Advance(step)) continue;
            Active.RemoveAt(index);
            if (ByElement.TryGetValue(entry.Element, out Entry? current) && ReferenceEquals(current, entry)) ByElement.Remove(entry.Element);
        }
        if (Active.Count > 0) return;
        CompositionTarget.Rendering -= OnFrame;
        _last = double.NaN;
    }

    private static void Cancel(Entry entry) {
        entry.Restore(); Active.Remove(entry);
        if (ByElement.TryGetValue(entry.Element, out Entry? current) && ReferenceEquals(current, entry)) ByElement.Remove(entry.Element);
        if (Active.Count != 0) return;
        CompositionTarget.Rendering -= OnFrame; _last = double.NaN;
    }

    private sealed class Entry {
        private readonly BitmapCache? _cache;
        private readonly object _localOpacity;
        private readonly double _targetOpacity;
        private readonly Transform? _transform;
        private readonly Point _origin;
        private readonly TransformGroup _group = new();
        private readonly MatrixTransform _motion;
        private readonly Vector _offset;
        private readonly double _delay;
        private double _elapsed;
        private bool _done;
        internal UIElement Element { get; }

        // 只有位移和缩放完全由本次进场控制时，才能按卡片的最终位置采样。
        internal bool PinsBackdrop => !_done && _cache is not null && ReferenceEquals(Element.CacheMode, _cache)
            && ReferenceEquals(Element.RenderTransform, _group) && (_transform is null || _transform.Value.IsIdentity)
            && (Element is not FrameworkElement owner || owner.LayoutTransform?.Value.IsIdentity != false);

        internal Entry(UIElement element, double delay, Vector offset, bool cache) {
            Element = element;
            _delay = delay;
            _offset = offset;
            _motion = new MatrixTransform(StartScale, 0, 0, StartScale, offset.X, offset.Y);
            _localOpacity = element.ReadLocalValue(UIElement.OpacityProperty);
            _targetOpacity = element.Opacity; // disabled or dimmed items keep their own resting opacity
            _transform = element.RenderTransform;
            _origin = element.RenderTransformOrigin;
            // 只在缩放、位移和淡入期间复用卡片图层，不接管控件自带的缓存或绑定。
            if (cache && element.CacheMode is null && element.ReadLocalValue(UIElement.CacheModeProperty) == DependencyProperty.UnsetValue) {
                _cache = new BitmapCache();
                element.CacheMode = _cache;
            }
            if (_transform is not null && !_transform.Value.IsIdentity) _group.Children.Add(_transform);
            _group.Children.Add(_motion);
            element.RenderTransformOrigin = new Point(.5, .5);
            element.RenderTransform = _group;
            element.Opacity = 0;
            if (element is FrameworkElement framework) framework.Unloaded += OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs args) => Cancel(this);

        /// <returns>False once the item has finished and its original state is restored.</returns>
        internal bool Advance(double step) {
            if (_done) return false;
            if (!ReferenceEquals(Element.RenderTransform, _group)) { Restore(); return false; }
            _elapsed += step;
            if (_elapsed <= _delay) return true;
            double t = (_elapsed - _delay) / Duration.TotalSeconds;
            if (t >= 1) { Restore(); return false; }
            double remaining = (1 - t) * (1 - t) * (1 - t);
            Element.Opacity = _targetOpacity * (1 - remaining);
            // 每帧只通知一次变换，避免玻璃层分别响应两个缩放轴和位移。
            double scale = 1 - (1 - StartScale) * remaining;
            _motion.Matrix = new Matrix(scale, 0, 0, scale, _offset.X * remaining, _offset.Y * remaining);
            return true;
        }

        internal void Restore() {
            if (_done) return;
            _done = true;
            if (Element is FrameworkElement framework) framework.Unloaded -= OnUnloaded;
            if (_cache is not null && ReferenceEquals(Element.ReadLocalValue(UIElement.CacheModeProperty), _cache))
                Element.ClearValue(UIElement.CacheModeProperty);
            if (_localOpacity == DependencyProperty.UnsetValue) Element.ClearValue(UIElement.OpacityProperty);
            else if (_localOpacity is System.Windows.Data.BindingExpressionBase binding)
                System.Windows.Data.BindingOperations.SetBinding(Element, UIElement.OpacityProperty, binding.ParentBindingBase);
            else Element.SetValue(UIElement.OpacityProperty, _localOpacity);
            if (!ReferenceEquals(Element.RenderTransform, _group)) return;
            Element.RenderTransform = _transform;
            Element.RenderTransformOrigin = _origin;
        }
    }
}
