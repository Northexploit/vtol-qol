using System;
using System.Collections.Generic;
using System.Text;

// =========================================================================
// === ПОЛНЫЙ ПОРЯДОК ЭЛЕМЕНТОВ РАЗБОРА БОЯ ================================
// =========================================================================
// Зачем этот файл. Раньше сортировки в разборе сравнивали только один ключ
// (время события, число сбитых, время пуска). List<T>.Sort — НЕ стабильная
// сортировка (introsort), а входной порядок берётся из перечисления словарей,
// у которого порядок не специфицирован. В результате отчёты с равными
// ключами выходили в произвольном порядке: два прогона одной сборки совпадали,
// а две сборки из ОДНИХ ЖЕ исходников (csc и Roslyn) давали разные отчёты —
// на ровном месте ломалась сверка результатов CLI-режимов.
//
// Правило: компараторы здесь доопределены до ПОЛНОГО порядка — сравнивают
// столько полей, сколько нужно, чтобы два разных элемента никогда не были
// «равны». Строки сравниваются через CompareOrdinal: сравнение не зависит от
// текущей культуры, поэтому отчёт одинаков на любой машине и локали.
// =========================================================================
public static class DebriefOrder
{
    // Сравнение текста для СОРТИРОВКИ ОТЧЁТА: сначала InvariantCulture без учёта
    // регистра (так «Whisker» не уезжает выше «ez» из-за кодов символов),
    // при полном равенстве — ordinal как арбитр, чтобы порядок остался полным.
    // Инвариантная культура не зависит от языка системы, поэтому порядок
    // одинаков на любой машине.
    public static int CmpText(string a, string b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) a = "";
        if (b == null) b = "";
        int c = string.Compare(a, b, StringComparison.InvariantCultureIgnoreCase);
        if (c != 0) return c;
        return string.CompareOrdinal(a, b);
    }

    private static int CmpStr(string a, string b)
    {
        return CmpText(a, b);
    }

    private static int CmpNum(double a, double b)
    {
        // NaN в данных повтора — обычное дело (высота/скорость неизвестны).
        // Приводим его к одному краю, чтобы порядок оставался полным.
        bool an = double.IsNaN(a), bn = double.IsNaN(b);
        if (an && bn) return 0;
        if (an) return 1;
        if (bn) return -1;
        return a.CompareTo(b);
    }

    // Событие хронологии: время, затем смысловая категория, вид, заголовок,
    // описание и координаты. Всё — по данным события, без обращения к порядку
    // коллекции-источника.
    public static int CompareEvents(TacticalEvent a, TacticalEvent b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return b == null ? 0 : -1;
        if (b == null) return 1;

        int c = CmpNum(a.Time, b.Time);
        if (c != 0) return c;
        c = CmpStr(a.Category, b.Category);
        if (c != 0) return c;
        c = CmpStr(a.Kind, b.Kind);
        if (c != 0) return c;
        c = CmpStr(a.Title, b.Title);
        if (c != 0) return c;
        c = CmpStr(a.Description, b.Description);
        if (c != 0) return c;
        c = CmpNum(a.WorldX, b.WorldX);
        if (c != 0) return c;
        c = CmpNum(a.WorldY, b.WorldY);
        if (c != 0) return c;
        return CmpStr(a.Advice, b.Advice);
    }

    // Пуск ракеты: время, затем тип ракеты, носитель, цель и результат.
    public static int CompareLaunches(DebriefLaunch a, DebriefLaunch b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return b == null ? 0 : -1;
        if (b == null) return 1;

        int c = CmpNum(a.Time, b.Time);
        if (c != 0) return c;
        c = CmpStr(a.MissileName, b.MissileName);
        if (c != 0) return c;
        c = CmpStr(a.Launcher, b.Launcher);
        if (c != 0) return c;
        c = CmpStr(a.TargetName, b.TargetName);
        if (c != 0) return c;
        c = CmpStr(a.Result, b.Result);
        if (c != 0) return c;
        c = CmpNum(a.FlightTime, b.FlightTime);
        if (c != 0) return c;
        return CmpStr(a.Side, b.Side);
    }

    // Луч РЛС/РЭБ: время начала, затем вид, источник, цель и координаты.
    public static int CompareBeams(TacticalBeam a, TacticalBeam b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return b == null ? 0 : -1;
        if (b == null) return 1;

        int c = CmpNum(a.StartTime, b.StartTime);
        if (c != 0) return c;
        c = CmpStr(a.Kind, b.Kind);
        if (c != 0) return c;
        c = CmpStr(a.FromId, b.FromId);
        if (c != 0) return c;
        c = CmpStr(a.FromName, b.FromName);
        if (c != 0) return c;
        c = CmpStr(a.ToId, b.ToId);
        if (c != 0) return c;
        c = CmpStr(a.ToName, b.ToName);
        if (c != 0) return c;
        c = CmpNum(a.FromX, b.FromX);
        if (c != 0) return c;
        c = CmpNum(a.FromY, b.FromY);
        if (c != 0) return c;
        c = CmpNum(a.ToX, b.ToX);
        if (c != 0) return c;
        c = CmpNum(a.ToY, b.ToY);
        if (c != 0) return c;
        c = CmpStr(a.JamMode, b.JamMode);
        if (c != 0) return c;
        return CmpStr(a.JamBand, b.JamBand);
    }

    // Строковые ключи отчётов (типы ракет): сначала по числу сверху вниз,
    // при равенстве — по имени. Без второго ключа таблица вооружения
    // переставлялась от сборки к сборке.
    public static int CompareCountDesc(string a, string b, int countA, int countB)
    {
        int c = countB.CompareTo(countA);
        if (c != 0) return c;
        return CmpText(a, b);
    }

    // ---------------------------------------------------------------------
    // === ПОРЯДОК ВЫЛЕТОВ (центр статистики) ==============================
    // ---------------------------------------------------------------------
    // «ИСТОРИЯ ВЫЛЕТОВ» и «РЕКОРДЫ» в окне статистики раньше сортировались
    // одним ключом (дата или число сбитых). Два вылета с одинаковой датой
    // (или одинаковым счётом) шли в порядке, который даёт List.Sort для
    // равных элементов, то есть произвольно: строки и столбцы диаграммы
    // перетасовывались между пересчётами. Здесь порядок доопределён до
    // полного: файл вылета уникален и служит последним арбитром.
    private static int CmpSortieTie(SortieRecord a, SortieRecord b)
    {
        int c = CmpText(a.Aircraft ?? "", b.Aircraft ?? "");
        if (c != 0) return c;
        c = CmpText(a.Map ?? "", b.Map ?? "");
        if (c != 0) return c;
        return string.CompareOrdinal(a.FilePath ?? "", b.FilePath ?? "");
    }

    // Самые свежие вылеты сверху (так показывает окно «ИСТОРИЯ ВЫЛЕТОВ»).
    public static int CompareSortiesNewestFirst(SortieRecord a, SortieRecord b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return b == null ? 0 : 1;
        if (b == null) return -1;
        int c = b.Date.CompareTo(a.Date);
        if (c != 0) return c;
        return CmpSortieTie(a, b);
    }

    // Больше сбитых — выше (диаграмма «Топ вылетов по сбитым»).
    public static int CompareSortiesByKills(SortieRecord a, SortieRecord b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return b == null ? 0 : 1;
        if (b == null) return -1;
        int c = b.Kills.CompareTo(a.Kills);
        if (c != 0) return c;
        c = b.Date.CompareTo(a.Date);
        if (c != 0) return c;
        return CmpSortieTie(a, b);
    }

    // Порядок ФАЙЛОВ ПОВТОРОВ при сканировании каталога. Directory.GetFiles порядок
    // не специфицирует: на NTFS он зависит от дерева каталога, поэтому после копирования
    // или пересоздания папки «ИСТОРИЯ ВЫЛЕТОВ» и строки stats.csv шли иначе при тех же
    // данных. Путь в наборе уникален, поэтому ordinal-сравнения достаточно, чтобы
    // порядок стал полным; культура здесь не участвует — путь не отображается как текст.
    public static int CompareReplayFiles(string a, string b)
    {
        return string.CompareOrdinal(a ?? "", b ?? "");
    }

    // ---------------------------------------------------------------------
    // === ПОРЯДОК БОРТОВ И ФАЙЛОВ =========================================
    // ---------------------------------------------------------------------
    // Борт в наборе идентифицируется полем Id, оно же уникально внутри сессии.
    // Порядок бортов нужен там, где из нескольких бортов игрока берётся ПЕРВЫЙ
    // (привязка событий лога к 3D-трекам): раньше сравнение шло только по FirstTime,
    // и при равном времени (события лога перебазируются к нулю, у двух бортов игрока
    // часто одно и то же время старта) координаты брались у произвольного борта.
    public static int CompareEntitiesByFirstTime(DebriefEntity a, DebriefEntity b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return b == null ? 0 : -1;
        if (b == null) return 1;

        int c = CmpNum(a.FirstTime, b.FirstTime);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Id ?? "", b.Id ?? "");
        if (c != 0) return c;
        return CmpText(a.Name, b.Name);
    }

    // Единый поток сэмплов всех бортов (экспорт ACMI): время, затем Id борта.
    // Раньше сортировка была только по времени, а у всех бортов общий шаг
    // дискретизации — то есть на каждом таймстемпе порядок объектов в ACMI задавал
    // List.Sort (нестабильный introsort) и порядок из парсеров. Два прогона из одних
    // исходников давали разные файлы при одинаковых данных. Для двух отсчётов одного
    // борта (дубль времени) сравнение даёт 0 — и это безопасно: строка в ACMI у них
    // одинаковая, состояние берётся через GetStateAt по тому же времени.
    public static int CompareTrackSamples(KeyValuePair<double, DebriefEntity> a, KeyValuePair<double, DebriefEntity> b)
    {
        int c = CmpNum(a.Key, b.Key);
        if (c != 0) return c;
        DebriefEntity ea = a.Value, eb = b.Value;
        if (ReferenceEquals(ea, eb)) return 0;
        if (ea == null) return eb == null ? 0 : -1;
        if (eb == null) return 1;
        return string.CompareOrdinal(ea.Id ?? "", eb.Id ?? "");
    }

    // Порядок файлов «сначала самые свежие»: время изменения (новее — выше), при
    // равном времени — полный путь (ordinal). Используется выбором журнала вылета
    // (FindFlightLogFile) и списком повторов для окна: оба брали первый файл из
    // Directory.GetFiles, то есть при равном mtime выбор зависел от файловой системы.
    // Время передаётся параметром намеренно: модуль порядка не ходит на диск сам.
    public static int CompareFilesNewestFirst(DateTime aTime, string a, DateTime bTime, string b)
    {
        int c = bTime.CompareTo(aTime);
        if (c != 0) return c;
        return CompareReplayFiles(a, b);
    }
}