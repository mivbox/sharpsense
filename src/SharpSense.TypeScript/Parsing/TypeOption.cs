namespace SharpSense.TypeScript.Parsing;

internal struct TypeOption<TFirst, TSecond>
{
    private TFirst _value1 = default!;
    private TSecond _value2 = default!;
    private bool _hasValue;
    private bool _isType2;

    public TypeOption()
    {
    }

    public TypeOption(TFirst value1)
    {
        this._value1 = value1;
        _hasValue = true;
    }

    public TypeOption(TSecond value2)
    {
        this._value2 = value2;
        _isType2 = true;
        _hasValue = true;
    }

    public readonly bool HasValue => _hasValue;

    public readonly bool HasValue1 => _hasValue && _isType2;

    public TFirst Value1
    {
        readonly get => _hasValue ? _value1 : default!;
        set
        {
            _value1 = value;
            _value2 = default!;
            _hasValue = true;
            _isType2 = false;
        }
    }

    public readonly bool HasValue2 => _hasValue && _isType2 == true;

    public TSecond Value2
    {
        readonly get => _value2;
        set
        {
            _value1 = default!;
            _value2 = value;
            _hasValue = true;
            _isType2 = true;
        }
    }

    public void Clear()
    {
        _hasValue = false;
        _value1 = default!;
        _value2 = default!;
    }
}
