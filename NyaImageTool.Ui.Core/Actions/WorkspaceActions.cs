using System;
using System.Collections.Generic;
using System.Linq;

namespace NyaImageTool.Ui.Core.Actions
{
    /// <summary>Stable action identifiers shared by mouse, menu, keyboard and tests.</summary>
    public static class WorkspaceActionIds
    {
        public const string ImageOpen = "image.open";
        public const string ImageSave = "image.save";
        public const string ImageSaveAs = "image.saveAs";
        public const string ImageClose = "image.close";
        public const string ImageRefresh = "image.refresh";

        public const string NodeOpen = "node.open";
        public const string NodeExportRaw = "node.exportRaw";
        public const string NodeReplace = "node.replace";
        public const string NodeDrop = "node.drop";

        public const string FsOpenEditor = "fs.openEditor";
        public const string FsProperties = "fs.properties";
        public const string FsCopy = "fs.copy";
        public const string FsMkdir = "fs.mkdir";
        public const string FsDelete = "fs.delete";
        public const string FsRename = "fs.rename";
        public const string FsUp = "fs.up";
        public const string FsRefresh = "fs.refresh";

        public const string DtbSetProperty = "dtb.setProperty";
        public const string DtbAddProperty = "dtb.addProperty";
        public const string DtbDeleteProperty = "dtb.deleteProperty";
        public const string DtbAddNode = "dtb.addNode";
        public const string DtbDeleteNode = "dtb.deleteNode";
        public const string DtbRefresh = "dtb.refresh";

        public const string ServiceStart = "service.start";
        public const string ServiceStop = "service.stop";
        public const string ServiceRefresh = "service.refresh";
    }

    /// <summary>
    /// One UI-independent command. The same catalog drives menus, toolbars, keyboard
    /// shortcuts and (in the future) mobile shells; availability is evaluated against the
    /// workspace state instead of being hard-coded in each frontend.
    /// </summary>
    public sealed class WorkspaceAction
    {
        public string Id { get; }
        public string Title { get; }
        public string Group { get; }
        public string Gesture { get; }
        public string Description { get; }
        private readonly Func<ImageWorkspace, bool> Availability;

        public WorkspaceAction(string Id, string Title, string Group, string Gesture, string Description,
            Func<ImageWorkspace, bool> Availability)
        {
            this.Id = Id;
            this.Title = Title;
            this.Group = Group;
            this.Gesture = Gesture ?? "";
            this.Description = Description ?? "";
            this.Availability = Availability;
        }

        public bool IsAvailable(ImageWorkspace Workspace) =>
            (Workspace != null) && ((Availability == null) || Availability(Workspace));

        public bool HasGesture => !String.IsNullOrEmpty(Gesture);
    }

    public static class WorkspaceActions
    {
        private static readonly WorkspaceAction[] Items = new[]
        {
            new WorkspaceAction(WorkspaceActionIds.ImageOpen, "Открыть образ…", "Образ", "Ctrl+O",
                "Открыть файл образа и определить его формат", W => true),
            new WorkspaceAction(WorkspaceActionIds.ImageSave, "Сохранить", "Образ", "Ctrl+S",
                "Пересобрать образ с изменениями и сохранить поверх исходного файла", W => W.HasImage && W.HasPlan),
            new WorkspaceAction(WorkspaceActionIds.ImageSaveAs, "Сохранить как…", "Образ", "Ctrl+Shift+S",
                "Пересобрать образ с изменениями в новый файл", W => W.HasImage && W.HasPlan),
            new WorkspaceAction(WorkspaceActionIds.ImageRefresh, "Перечитать образ", "Образ", "Ctrl+Shift+R",
                "Закрыть текущее состояние и повторно открыть файл с диска", W => W.HasImage),
            new WorkspaceAction(WorkspaceActionIds.ImageClose, "Закрыть образ", "Образ", "Ctrl+W",
                "Освободить загруженный образ и остановить сетевые сервисы", W => W.HasImage),

            new WorkspaceAction(WorkspaceActionIds.NodeOpen, "Открыть узел", "Узел", "F4",
                "Открыть редактор ФС, просмотр ядра или редактор DTB для выбранного узла", W => W.CanOpenSelectedNode),
            new WorkspaceAction(WorkspaceActionIds.NodeExportRaw, "Экспорт узла (raw)…", "Узел", "Ctrl+E",
                "Сохранить содержимое выбранного узла как есть", W => W.HasSelectedNode),
            new WorkspaceAction(WorkspaceActionIds.NodeReplace, "Заменить узел…", "Узел", "Ctrl+R",
                "Заменить выбранный листовой узел блобом из файла (опционально — из подобранного узла-источника)", W => W.CanReplaceSelectedNode),
            new WorkspaceAction(WorkspaceActionIds.NodeDrop, "Удалить узел из контейнера", "Узел", "Delete",
                "Убрать выбранный дочерний узел при пересборке контейнера", W => W.CanDropSelectedNode),

            new WorkspaceAction(WorkspaceActionIds.FsOpenEditor, "Редактор файловой системы", "ФС", "F3",
                "Открыть двухпанельный редактор для выбранной ФС", W => W.CanOpenSelectedFilesystem),
            new WorkspaceAction(WorkspaceActionIds.FsProperties, "Свойства файла…", "ФС редактор", "Alt+Enter",
                "Права (rwx и suid/sgid/sticky), владелец, группа, временные метки и xattr выбранного элемента образа", W => W.HasOpenedFilesystem),
            new WorkspaceAction(WorkspaceActionIds.FsCopy, "Копировать в соседнюю панель", "ФС редактор", "F5",
                "Скопировать выбранные элементы из активной панели в текущий каталог соседней панели", W => W.HasOpenedFilesystem),
            new WorkspaceAction(WorkspaceActionIds.FsMkdir, "Создать папку", "ФС редактор", "F7",
                "Создать каталог в активной панели", W => W.HasOpenedFilesystem),
            new WorkspaceAction(WorkspaceActionIds.FsDelete, "Удалить", "ФС редактор", "F8",
                "Удалить выбранные элементы в активной панели", W => W.HasOpenedFilesystem),
            new WorkspaceAction(WorkspaceActionIds.FsRename, "Переименовать", "ФС редактор", "F2",
                "Переименовать выбранный элемент в активной панели", W => W.HasOpenedFilesystem),
            new WorkspaceAction(WorkspaceActionIds.FsUp, "На уровень вверх", "ФС редактор", "Back",
                "Перейти в родительский каталог активной панели", W => W.HasOpenedFilesystem),
            new WorkspaceAction(WorkspaceActionIds.FsRefresh, "Обновить панели", "ФС редактор", "Ctrl+Shift+F5",
                "Перечитать списки файлов на обеих панелях", W => W.HasOpenedFilesystem),

            new WorkspaceAction(WorkspaceActionIds.DtbSetProperty, "Применить значение свойства", "DTB", "Ctrl+Enter",
                "Разобрать значение в синтаксисе dtc и записать его в выбранное свойство", W => W.HasOpenedDevtree),
            new WorkspaceAction(WorkspaceActionIds.DtbAddProperty, "Добавить свойство", "DTB", "",
                "Добавить новое свойство в выбранный узел", W => W.HasOpenedDevtree),
            new WorkspaceAction(WorkspaceActionIds.DtbDeleteProperty, "Удалить свойство", "DTB", "Delete",
                "Удалить выбранное свойство из узла", W => W.HasOpenedDevtree),
            new WorkspaceAction(WorkspaceActionIds.DtbAddNode, "Добавить дочерний узел", "DTB", "Insert",
                "Создать дочерний узел внутри выбранного узла", W => W.HasOpenedDevtree),
            new WorkspaceAction(WorkspaceActionIds.DtbDeleteNode, "Удалить узел", "DTB", "",
                "Удалить выбранный узел (кроме корня)", W => W.HasOpenedDevtree),
            new WorkspaceAction(WorkspaceActionIds.DtbRefresh, "Перечитать дерево", "DTB", "F5",
                "Заново построить представление DTB", W => W.HasOpenedDevtree),

            new WorkspaceAction(WorkspaceActionIds.ServiceStart, "Запустить сервис", "Сервисы", "",
                "Запустить SFTP, NFS или TFTP сервис для текущего образа", W => W.HasImage),
            new WorkspaceAction(WorkspaceActionIds.ServiceStop, "Остановить сервис", "Сервисы", "",
                "Остановить выбранный сетевой сервис", W => W.HasImage),
            new WorkspaceAction(WorkspaceActionIds.ServiceRefresh, "Обновить состояние", "Сервисы", "",
                "Перечитать состояние сервисов", W => true),
        };

        public static IReadOnlyList<WorkspaceAction> All => Items;

        public static WorkspaceAction Find(string Id) =>
            Items.FirstOrDefault(A => String.Equals(A.Id, Id, StringComparison.Ordinal));

        public static string FormatTitle(string Id, bool WithGesture = true)
        {
            var Action = Find(Id);
            if (Action == null)
                return Id;

            return (WithGesture && Action.HasGesture) ? $"{Action.Title}\t{Action.Gesture}" : Action.Title;
        }
    }
}
