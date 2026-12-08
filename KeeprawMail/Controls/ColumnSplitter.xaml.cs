using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace KeeprawMail.Controls
{
    /// <summary>两栏之间可左右拖动的分隔条。只报告拖了多少，宽度怎么变由页面决定。</summary>
    public sealed partial class ColumnSplitter : UserControl
    {
        private bool _dragging;
        private double _lastX;

        /// <summary>拖动中：参数是这一次移动的横向距离（向右为正）。</summary>
        public event EventHandler<double>? Dragged;

        /// <summary>松开鼠标，拖动结束。</summary>
        public event EventHandler? DragCompleted;

        /// <summary>是否在分隔条中间画一条细线。</summary>
        public bool ShowLine
        {
            get => Line.Visibility == Visibility.Visible;
            set => Line.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }

        public ColumnSplitter()
        {
            InitializeComponent();
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
            PointerPressed += OnPointerPressed;
            PointerMoved += OnPointerMoved;
            PointerReleased += OnPointerEnded;
            PointerCaptureLost += OnPointerEnded;
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!CapturePointer(e.Pointer)) return;
            _dragging = true;
            _lastX = e.GetCurrentPoint(null).Position.X;
            e.Handled = true;
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_dragging) return;
            var x = e.GetCurrentPoint(null).Position.X;
            var delta = x - _lastX;
            if (delta == 0) return;
            _lastX = x;
            Dragged?.Invoke(this, delta);
            e.Handled = true;
        }

        private void OnPointerEnded(object sender, PointerRoutedEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            ReleasePointerCapture(e.Pointer);
            DragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }
}
