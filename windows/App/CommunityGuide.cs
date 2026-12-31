namespace LocalRedact;

internal sealed class CommunityGuide : Form
{
    internal CommunityGuide()
    {
        Text = "Быстрый старт · " + Community.Title;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(710, 650);
        MinimumSize = new Size(520, 460);
        var page = Ui.Grid(1, 5);
        page.Padding = new Padding(18);
        page.RowStyles.Add(new(SizeType.AutoSize));
        page.RowStyles.Add(new(SizeType.AutoSize));
        page.RowStyles.Add(new(SizeType.Absolute, 115));
        page.RowStyles.Add(new(SizeType.Percent, 100));
        page.RowStyles.Add(new(SizeType.AutoSize));
        var title = Ui.Label(Community.Title + " · Windows x64");
        title.Font = new Font(Font.FontFamily, 15, FontStyle.Bold);
        page.Controls.Add(title, 0, 0);
        page.Controls.Add(Ui.Label("Локальная проверка на вымышленных данных без ИИ и личных словарей"), 0, 1);
        var example = Ui.Editor(true);
        example.Text = Community.Sample;
        example.AccessibleName = "Пример";
        var run = Ui.Button("Обезличить пример");
        bool masked = false;
        run.Click += (_, _) => {
            try {
                example.Text = masked ? Community.Sample : Community.Demo();
                masked = !masked;
                run.Text = masked ? "Вернуть пример" : "Обезличить пример";
            } catch { Ui.Error(this,"Проверка не выполнена. Проверьте подключённый пакет правил."); }
        };
        var row = Ui.Grid(2, 1);
        row.ColumnStyles.Add(new(SizeType.Percent, 100));
        row.ColumnStyles.Add(new(SizeType.AutoSize));
        row.Controls.Add(example, 0, 0);
        row.Controls.Add(run, 1, 0);
        page.Controls.Add(row, 0, 2);
        var guide = Ui.Editor(true);
        guide.Font = new Font(Font.FontFamily, 10);
        guide.AccessibleName = "Как начать";
        guide.Text = string.Join(Environment.NewLine + Environment.NewLine, new[] {
            "1. Откройте «Вставить текст» или добавьте файлы и выберите папку для результата.",
            "2. Нажмите «Найти совпадения» или «Просмотреть файл…». Проверьте выделение и отметьте пропуски. Для повторяющихся значений используйте рабочий словарь.",
            "3. Проверьте готовую копию и отчёт. Просмотрите пропущенные части, изображения и вложения вручную. Не пересылайте отчёт вместе с документом.",
            "Восстановление требует локальной карты и пароля. Не включайте эту функцию, если хранение исходных данных запрещено. Некоторые замены необратимы.",
            "Словарь сохраняется автоматически. Данные приложения находятся в %LOCALAPPDATA%\\LocalRedactCommunity.",
            "Для базовой работы ИИ не нужен. При использовании OpenCode проверьте, где выбранный провайдер обрабатывает текст."
        });
        page.Controls.Add(guide, 0, 3);
        var close = Ui.Button("Закрыть", Close);
        CancelButton = close;
        page.Controls.Add(close, 0, 4);
        Controls.Add(page);
    }
}
