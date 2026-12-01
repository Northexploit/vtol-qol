using System;
using System.Collections.Generic;
using System.ComponentModel;

// Одно действие автопочинки. Тип остался в глобальном namespace: его собирает
// LiveryManagerForm, а он ещё WinForms-окно (§14 AGENTS.md).
public class LiveryFixOption
{
    public string Key;      // внутренний код действия
    public string Title;    // текст для пользователя
    public int Count;       // сколько объектов затронуто
    public bool Checked;    // по умолчанию включено?
}

namespace VtolQol.Ui
{
    // Строка списка действий: подпись для человека + галочка + код действия.
    // INotifyPropertyChanged нужен кнопке «Исправить»: она гаснет, когда не отмечено
    // ни одного действия (иначе окно закрывалось, а вызывающая сторона молча выходила).
    public class LiveryFixRow : INotifyPropertyChanged
    {
        public string Label { get; set; }
        public string Key { get; set; }

        private bool accepted;

        public bool Accepted
        {
            get { return accepted; }
            set
            {
                if (accepted == value) return;
                accepted = value;
                PropertyChangedEventHandler h = PropertyChanged;
                if (h != null) h(this, new PropertyChangedEventArgs("Accepted"));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    // =====================================================================
    // === ОКНО «АВТОПОЧИНКА ЛИВРЕЙ» (порт LiveryFixForm) ==================
    // =====================================================================
    // Ничего не удаляется и не переименовывается без явного согласия:
    // пользователь видит список действий и снимает ненужные галочки.
    public partial class LiveryFixWindow : ChromeWindow
    {
        private readonly List<LiveryFixRow> rows = new List<LiveryFixRow>();

        // Коды действий, отмеченные пользователем. Читаются вызывающей стороной
        // после ShowDialog (в WinForms это было поле AcceptedKeys).
        public List<string> AcceptedKeys = new List<string>();

        // Нажата ли «Исправить». В WinForms это различалось по DialogResult.OK,
        // поэтому вызывающая сторона должна проверить флаг: иначе отмена
        // выглядела бы как согласие на пустой список.
        public bool Applied;

        public LiveryFixWindow(List<LiveryFixOption> options)
        {
            InitializeComponent();

            int foundProblems = 0;
            if (options != null)
            {
                foreach (LiveryFixOption o in options)
                {
                    LiveryFixRow row = new LiveryFixRow();
                    row.Label = o.Count > 0 ? (o.Title + "  (" + o.Count + ")") : o.Title;
                    row.Accepted = o.Checked;
                    row.Key = o.Key;
                    rows.Add(row);
                    foundProblems += o.Count > 0 ? o.Count : 0;
                }
            }

            // Секция называлась «ЧТО НАЙДЕНО», а найденное показывалось только цифрами
            // в подписях галочек. Общая сумма выводится отдельной строкой.
            lblFound.Text = "Найдено проблем: " + foundProblems.ToString();

            // Кнопка гаснет, пока ни одно действие не отмечено.
            foreach (LiveryFixRow row in rows) row.PropertyChanged += delegate { UpdateApplyState(); };

            optionsList.ItemsSource = rows;

            btnApply.AccentColor = UiTheme.Accent;
            btnCancel.AccentColor = UiTheme.TextDim;

            btnApply.Click += delegate { Apply(); };
            btnCancel.Click += delegate { Close(); };

            UpdateApplyState();
        }

        // «Исправить» без единой галочки не закрывает окно и не считается согласием:
        // раньше окно исчезало, вызывающая сторона видела пустой список и молча
        // выходила — пользователь не понимал, починилось что-нибудь или нет.
        private void Apply()
        {
            Collect();
            if (AcceptedKeys.Count == 0)
            {
                UiMessageBox.Show(this, "Ничего не отмечено — исправлять нечего.", "Автопочинка", false);
                return;
            }
            Applied = true;
            Close();
        }

        private void UpdateApplyState()
        {
            if (btnApply == null) return;
            bool any = false;
            foreach (LiveryFixRow row in rows) if (row.Accepted) { any = true; break; }
            btnApply.IsEnabled = any;
        }

        // Собираем отмеченные коды по порядку строк (как цикл по индексам в
        // WinForms-версии). Двусторонняя привязка уже держит Accepted в рядах,
        // поэтому здесь только отбор.
        private void Collect()
        {
            AcceptedKeys.Clear();
            foreach (LiveryFixRow row in rows)
                if (row.Accepted) AcceptedKeys.Add(row.Key);
        }
    }
}