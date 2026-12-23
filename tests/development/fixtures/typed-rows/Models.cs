namespace Inventory;

public class Desktop
{
    public System.Collections.ObjectModel.ObservableCollection<Row> Rows { get; } = new();
    public string Title => "Inventory";
}

public class Row
{
    public string RowName => "Name";
}
