using Cad2Nc.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Printing;
using Windows.Graphics.Printing;

namespace Cad2Nc.App;

internal enum BoardLabelPrintResult
{
    Submitted,
    Canceled,
    Failed
}

internal interface IBoardLabelPrinter : IDisposable
{
    Task<BoardLabelPrintResult> PrintAsync(IntPtr windowHandle, IReadOnlyList<BoardLabelInfo> labels, CancellationToken cancellationToken = default);
}

/// <summary>WinUI 3 bridge for the Windows system print preview and printer dialog.</summary>
internal sealed class WindowsBoardLabelPrinter : IBoardLabelPrinter
{
    private static readonly TimeSpan TaskRequestTimeout = TimeSpan.FromSeconds(5);
    private PrintDocument? _printDocument;
    private IPrintDocumentSource? _printDocumentSource;
    private PrintManager? _printManager;
    private PrintTask? _activeTask;
    private TaskCompletionSource<PrintTaskCompletion>? _completionSource;
    private TaskCompletionSource<bool>? _taskCreatedSource;
    private sealed record PrintPage(Canvas Paper, Viewbox Host, BoardLabelPage Label);
    private readonly List<PrintPage> _pages = [];
    private IReadOnlyList<BoardLabelInfo> _labels = [];
    private bool _inProgress;

    public async Task<BoardLabelPrintResult> PrintAsync(IntPtr windowHandle, IReadOnlyList<BoardLabelInfo> labels, CancellationToken cancellationToken = default)
    {
        if (labels.Count == 0) throw new ArgumentException("没有可打印的标签。", nameof(labels));
        if (!PrintManager.IsSupported()) throw new PlatformNotSupportedException("当前设备不支持 Windows 打印。");
        if (_inProgress || _printDocument is not null) throw new InvalidOperationException("打印流程已在进行中。");
        cancellationToken.ThrowIfCancellationRequested();

        _inProgress = true;
        try
        {
            var pages = new List<PrintPage>(labels.Count);
            foreach (var label in labels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = new Canvas();
                var visual = await BoardLabelPage.CreateAsync(label);
                var host = new Viewbox { Child = visual.Root, Stretch = Stretch.Uniform };
                page.Children.Add(host);
                pages.Add(new PrintPage(page, host, visual));
            }
            cancellationToken.ThrowIfCancellationRequested();

            var completionSource = new TaskCompletionSource<PrintTaskCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            var taskCreatedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _labels = labels;
            _pages.Clear();
            _pages.AddRange(pages);
            _completionSource = completionSource;
            _taskCreatedSource = taskCreatedSource;

            using var cancellationRegistration = cancellationToken.Register(() =>
            {
                taskCreatedSource.TrySetCanceled(cancellationToken);
                completionSource.TrySetCanceled(cancellationToken);
            });

            Register(windowHandle);
            try
            {
                var shown = await Windows.Graphics.Printing.PrintManagerInterop.ShowPrintUIForWindowAsync(windowHandle);
                if (!shown)
                {
                    if (taskCreatedSource.Task.IsCompletedSuccessfully && taskCreatedSource.Task.Result)
                        return MapCompletion(await completionSource.Task);
                    return BoardLabelPrintResult.Failed;
                }

                // ShowPrintUIForWindowAsync resolves as soon as the Print UI opens.
                // Wait for Windows to create the PrintTask, then await PrintTask.Completed
                // before unregistering PrintDocument and PrintManager handlers.
                if (!taskCreatedSource.Task.IsCompleted)
                {
                    var winner = await Task.WhenAny(taskCreatedSource.Task, Task.Delay(TaskRequestTimeout, cancellationToken));
                    if (winner != taskCreatedSource.Task)
                        return BoardLabelPrintResult.Canceled;
                }

                var created = await taskCreatedSource.Task;
                if (!created)
                {
                    if (completionSource.Task.IsFaulted)
                        await completionSource.Task;
                    return BoardLabelPrintResult.Failed;
                }

                var completion = await completionSource.Task;
                return MapCompletion(completion);
            }
            finally
            {
                Unregister();
            }
        }
        finally
        {
            _inProgress = false;
        }
    }

    internal static BoardLabelPrintResult MapCompletion(PrintTaskCompletion completion) => completion switch
    {
        PrintTaskCompletion.Submitted => BoardLabelPrintResult.Submitted,
        PrintTaskCompletion.Canceled or PrintTaskCompletion.Abandoned => BoardLabelPrintResult.Canceled,
        _ => BoardLabelPrintResult.Failed
    };

    private void Register(IntPtr windowHandle)
    {
        if (_printDocument is not null) throw new InvalidOperationException("打印流程已在进行中。");
        _printManager = Windows.Graphics.Printing.PrintManagerInterop.GetForWindow(windowHandle);
        _printManager.PrintTaskRequested += PrintTaskRequested;
        _printDocument = new PrintDocument();
        _printDocumentSource = _printDocument.DocumentSource;
        _printDocument.Paginate += Paginate;
        _printDocument.GetPreviewPage += GetPreviewPage;
        _printDocument.AddPages += AddPages;
    }

    private void Unregister()
    {
        var activeTask = Interlocked.Exchange(ref _activeTask, null);
        if (activeTask is not null) activeTask.Completed -= PrintTask_Completed;
        var taskCreated = Interlocked.Exchange(ref _taskCreatedSource, null);
        taskCreated?.TrySetCanceled();
        var completion = Interlocked.Exchange(ref _completionSource, null);
        completion?.TrySetCanceled();

        if (_printDocument is not null)
        {
            _printDocument.Paginate -= Paginate;
            _printDocument.GetPreviewPage -= GetPreviewPage;
            _printDocument.AddPages -= AddPages;
        }
        if (_printManager is not null) _printManager.PrintTaskRequested -= PrintTaskRequested;
        _printDocument = null;
        _printDocumentSource = null;
        _printManager = null;
        _pages.Clear();
        _labels = [];
    }

    public void Dispose() => Unregister();

    private void PrintTaskRequested(PrintManager sender, PrintTaskRequestedEventArgs args)
    {
        var source = _printDocumentSource;
        var completionSource = _completionSource;
        var taskCreatedSource = _taskCreatedSource;
        if (source is null || completionSource is null || taskCreatedSource is null) return;
        var title = _labels.Count == 1 ? $"CAD2NC 标签 · {_labels[0].BoardId}" : $"CAD2NC 标签 · {_labels.Count} 张";
        try
        {
            var task = args.Request.CreatePrintTask(title, request => request.SetSource(source));
            var previous = Interlocked.Exchange(ref _activeTask, task);
            if (previous is not null) previous.Completed -= PrintTask_Completed;
            task.Completed += PrintTask_Completed;
            taskCreatedSource.TrySetResult(true);
        }
        catch (Exception error)
        {
            // Fault completionSource before signaling taskCreatedSource so the awaiting
            // continuation always observes the exception instead of racing past it.
            completionSource.TrySetException(error);
            taskCreatedSource.TrySetResult(false);
        }
    }

    private void PrintTask_Completed(PrintTask sender, PrintTaskCompletedEventArgs args)
    {
        sender.Completed -= PrintTask_Completed;
        Interlocked.CompareExchange(ref _activeTask, null, sender);
        _completionSource?.TrySetResult(args.Completion);
    }

    private void Paginate(object sender, PaginateEventArgs e)
    {
        if (sender is not PrintDocument document) return;
        try
        {
            var description = e.PrintTaskOptions.GetPageDescription(0);
            var size = description.PageSize;
            var area = description.ImageableRect;
            var layout = BoardLabelLayout.Fit(size.Width, size.Height, area.X, area.Y, area.Width, area.Height);
            foreach (var (page, label, visual) in _pages)
            {
                page.Width = size.Width;
                page.Height = size.Height;
                visual.Qr.Width = visual.Qr.Height = layout.QrSide(visual.Modules, description.DpiX, description.DpiY);
                label.Width = layout.Width;
                label.Height = layout.Height;
                Canvas.SetLeft(label, layout.X);
                Canvas.SetTop(label, layout.Y);
                page.Measure(size);
                page.Arrange(new Windows.Foundation.Rect(0, 0, size.Width, size.Height));
            }
            document.SetPreviewPageCount(_pages.Count, PreviewPageCountType.Final);
        }
        catch (Exception error)
        {
            document.SetPreviewPageCount(0, PreviewPageCountType.Final);
            _completionSource?.TrySetException(error);
        }
    }

    private void GetPreviewPage(object sender, GetPreviewPageEventArgs e)
    {
        if (sender is PrintDocument document && e.PageNumber > 0 && e.PageNumber <= _pages.Count)
            document.SetPreviewPage(e.PageNumber, _pages[e.PageNumber - 1].Paper);
    }

    private void AddPages(object sender, AddPagesEventArgs e)
    {
        if (sender is not PrintDocument document) return;
        foreach (var page in _pages) document.AddPage(page.Paper);
        document.AddPagesComplete();
    }
}
